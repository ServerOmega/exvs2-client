using System.Net;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Import pictures from an old card server wwwroot into the Client's data/pictures folder.
/// Synthetic files only (no game art).</summary>
public class CardImageImportTests
{
    private static readonly byte[] SuitA = { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 };
    private static readonly byte[] SuitB = { 0x52, 0x49, 0x46, 0x46, 9, 8, 7, 6 };
    private static readonly byte[] Pilot = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1 };

    public static string Wwwroot(bool mobileSuits = true, bool extraJunk = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2picimp-" + Guid.NewGuid().ToString("n")[..10]);
        var www = Path.Combine(root, "mm-server", "wwwroot");
        Directory.CreateDirectory(Path.Combine(www, "images", "mobile_suits"));
        Directory.CreateDirectory(Path.Combine(www, "images", "pilots"));
        Directory.CreateDirectory(Path.Combine(www, "images", "gauges"));
        Directory.CreateDirectory(Path.Combine(www, "data", "titles"));
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "1.webp"), SuitA);
        File.WriteAllBytes(Path.Combine(www, "images", "pilots", "10_0.webp"), Pilot);
        File.WriteAllBytes(Path.Combine(www, "images", "gauges", "1.webp"), Pilot);
        File.WriteAllText(Path.Combine(www, "data", "titles", "Titles.json"), "[{\"Id\":1,\"Value\":\"Ace\"}]");
        if (mobileSuits)
            File.WriteAllText(Path.Combine(www, "data", "MobileSuits.json"), "[{\"Id\":1,\"Value\":\"Gundam\",\"Pilot\":10}]");
        if (extraJunk)
        {
            File.WriteAllText(Path.Combine(www, "images", "notes.txt"), "secret");
            File.WriteAllText(Path.Combine(www, "data", "MobileSuits.json.br"), "compressed");
            File.WriteAllBytes(Path.Combine(www, "tool.exe"), new byte[] { 0x4D, 0x5A, 1, 2 });
            File.WriteAllText(Path.Combine(root, "outside.webp"), "OUTSIDE");
            File.WriteAllText(Path.Combine(root, "ServerInfinite.db"), "db");
        }
        return root;
    }

    static string Www(string root) => Path.Combine(root, "mm-server", "wwwroot");

    [Fact]
    public void Server_Infinite_install_folder_is_accepted()
    {
        // Players pick the Server-Infinite folder itself, not necessarily its wwwroot.
        var root = Path.Combine(Path.GetTempPath(), "exvs2si-" + Guid.NewGuid().ToString("n")[..10]);
        var www = Path.Combine(root, "wwwroot");
        Directory.CreateDirectory(Path.Combine(www, "images", "mobile_suits"));
        Directory.CreateDirectory(Path.Combine(www, "data"));
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "1.webp"), SuitA);
        File.WriteAllText(Path.Combine(www, "data", "MobileSuits.json"), "[{\"Id\":1,\"Value\":\"Gundam\"}]");
        try
        {
            Assert.Null(CardImageImport.Validate(root, out var detected));
            Assert.Equal(www, detected);
            var prev = CardImageImport.Preview(root);
            Assert.True(prev.Finished);
            Assert.Equal(2, prev.Copied);   // one picture + MobileSuits.json
            Assert.Equal(0, prev.Skipped);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Invalid_folder_is_refused()
    {
        Assert.NotNull(CardImageImport.Validate("", out var none));
        Assert.Null(none);
        Assert.NotNull(CardImageImport.Validate("/no/such/path", out _));
        var root = Wwwroot(mobileSuits: false);
        try
        {
            var msg = CardImageImport.Validate(Path.Combine(root, "mm-server"), out _);
            Assert.NotNull(msg);
            Assert.Contains("MobileSuits.json", msg);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Import_copies_only_images_and_catalog_json_and_is_idempotent()
    {
        var root = Wwwroot();
        await using var c = await TestClient.Start();
        try
        {
            var first = CardImageImport.Run(c.Rt, Path.Combine(root, "mm-server"));
            Assert.True(first.Finished);
            // mobile_suits/1.webp, pilots/10_0.webp, gauges/1.webp, Titles.json, MobileSuits.json
            Assert.Equal(5, first.Copied);
            Assert.Equal(0, first.Updated);
            Assert.Equal(0, first.Unchanged);
            Assert.Equal(0, first.Skipped);
            Assert.Equal(2, first.Categories["data"]);
            Assert.Equal(1, first.Categories["mobile_suits"]);
            Assert.Equal(1, first.Categories["pilots"]);
            Assert.Equal(1, first.Categories["gauges"]);
            var dest = CardImageImport.PathOf(c.Data);
            Assert.True(File.Exists(Path.Combine(dest, "images", "mobile_suits", "1.webp")));
            Assert.True(File.Exists(Path.Combine(dest, "data", "MobileSuits.json")));
            Assert.False(File.Exists(Path.Combine(dest, "images", "notes.txt")));
            Assert.False(File.Exists(Path.Combine(dest, "data", "MobileSuits.json.br")));
            Assert.False(File.Exists(Path.Combine(dest, "tool.exe")));
            Assert.False(Directory.EnumerateFiles(dest, "*.exe", SearchOption.AllDirectories).Any());
            Assert.False(Directory.EnumerateFiles(dest, "*.db", SearchOption.AllDirectories).Any());

            var second = CardImageImport.Run(c.Rt, Www(root));
            Assert.Equal(0, second.Copied);
            Assert.Equal(0, second.Updated);
            Assert.Equal(5, second.Unchanged);
            Assert.Equal(0, second.Skipped);

            // [2026-12-08] a picture that is already here is never replaced, even when the source copy changed ...
            File.WriteAllBytes(Path.Combine(Www(root), "images", "mobile_suits", "1.webp"), SuitB);
            File.SetLastWriteTimeUtc(Path.Combine(Www(root), "images", "mobile_suits", "1.webp"), DateTime.UtcNow.AddMinutes(1));
            var third = CardImageImport.Run(c.Rt, Www(root));
            Assert.Equal(0, third.Updated);
            Assert.Equal(5, third.Unchanged);
            Assert.Equal(0, third.PicturesAdded);
            Assert.Equal(3, third.PicturesSkipped);
            Assert.Equal(SuitA, File.ReadAllBytes(Path.Combine(dest, "images", "mobile_suits", "1.webp")));
            // ... but a changed name list is refreshed
            File.WriteAllText(Path.Combine(Www(root), "data", "titles", "Titles.json"), "[{\"Id\":1,\"Value\":\"Ace\"},{\"Id\":2,\"Value\":\"Star\"}]");
            var fourth = CardImageImport.Run(c.Rt, Www(root));
            Assert.Equal(1, fourth.Updated);
            Assert.Equal(4, fourth.Unchanged);
            Assert.Contains("Star", File.ReadAllText(Path.Combine(dest, "data", "titles", "Titles.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Import_skips_outbound_symlinks_and_stays_inside_the_pictures_folder()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Wwwroot();
        await using var c = await TestClient.Start();
        try
        {
            var www = Www(root);
            File.CreateSymbolicLink(Path.Combine(www, "images", "mobile_suits", "evil.webp"), Path.Combine(root, "outside.webp"));
            var result = CardImageImport.Run(c.Rt, www);
            var dest = CardImageImport.PathOf(c.Data);
            var evil = Path.Combine(dest, "images", "mobile_suits", "evil.webp");
            Assert.False(File.Exists(evil));
            Assert.True(result.Skipped >= 1 || !File.Exists(evil));
            Assert.DoesNotContain("OUTSIDE", string.Join("", Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
            // dest stays under data/pictures
            Assert.All(Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories), f =>
                Assert.StartsWith(Path.GetFullPath(dest) + Path.DirectorySeparatorChar, Path.GetFullPath(f)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Endpoints_import_then_prefer_the_local_copy_and_fall_back_per_file()
    {
        var a = Wwwroot();
        var bRoot = Path.Combine(Path.GetTempPath(), "exvs2piclive-" + Guid.NewGuid().ToString("n")[..10]);
        var b = Path.Combine(bRoot, "wwwroot");
        Directory.CreateDirectory(Path.Combine(b, "images", "mobile_suits"));
        Directory.CreateDirectory(Path.Combine(b, "data"));
        File.WriteAllBytes(Path.Combine(b, "images", "mobile_suits", "1.webp"), SuitB); // would lose to imported
        File.WriteAllBytes(Path.Combine(b, "images", "mobile_suits", "2.webp"), SuitB); // only in live
        File.WriteAllText(Path.Combine(b, "data", "MobileSuits.json"), "[]");
        await using var c = await TestClient.Start();
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/images/import", new { folder = a })).StatusCode); // no MobileSuits at server root
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/images/import", new { folder = "relative/wwwroot" })).StatusCode);
            var preview = await c.Post("api/op/images/import/preview", new { folder = Www(a) });
            Assert.Equal(5, preview["copied"]!.GetValue<int>());

            await c.Post("api/op/images/import", new { folder = Www(a) });
            await CardImageImport.Wait(c.Rt);
            var job = await c.Get("api/op/images/import");
            Assert.True(job["finished"]!.GetValue<bool>());
            Assert.Equal(5, job["copied"]!.GetValue<int>());
            Assert.Null(job["error"]);

            var st = await c.Get("api/imagesource");
            Assert.True(st["imported"]!.GetValue<bool>());
            Assert.Equal("imported", st["source"]!.GetValue<string>());
            Assert.True(st["available"]!.GetValue<bool>());

            // imported still serves after the source folder is gone
            Directory.Delete(a, true); a = null!;
            var img = await c.Http.GetAsync("api/img/mobile_suits/1.webp");
            Assert.Equal(HttpStatusCode.OK, img.StatusCode);
            Assert.Equal(SuitA, await img.Content.ReadAsByteArrayAsync());
            Assert.Contains("Gundam", await c.Http.GetStringAsync("api/catalog/MobileSuits.json"));

            // per-file fallback to a live folder for a picture the import doesn't have
            await c.Post("api/op/imagesource", new { folder = b });
            var two = await c.Http.GetAsync("api/img/mobile_suits/2.webp");
            Assert.Equal(HttpStatusCode.OK, two.StatusCode);
            Assert.Equal(SuitB, await two.Content.ReadAsByteArrayAsync());
            // imported wins over the live folder for the same path
            Assert.Equal(SuitA, await (await c.Http.GetAsync("api/img/mobile_suits/1.webp")).Content.ReadAsByteArrayAsync());

            await c.Post("api/op/images/imported/remove", new { });
            Assert.False((await c.Get("api/imagesource"))["imported"]!.GetValue<bool>());
            Assert.False(Directory.Exists(CardImageImport.PathOf(c.Data)));
            // live folder still serves 2; imported-only 10_0.webp is gone
            Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/img/mobile_suits/2.webp")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/img/pilots/10_0.webp")).StatusCode);
            // after remove, 1.webp comes from the live folder
            Assert.Equal(SuitB, await (await c.Http.GetAsync("api/img/mobile_suits/1.webp")).Content.ReadAsByteArrayAsync());
        }
        finally
        {
            if (a is not null && Directory.Exists(a)) Directory.Delete(a, true);
            if (Directory.Exists(bRoot)) Directory.Delete(bRoot, true);
        }
    }

    [Fact]
    public void Settings_and_setup_pages_have_the_import_ui()
    {
        string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var settings = Asset("settings.html");
        var setup = Asset("setup.html");
        var js = Asset("app.js");
        Assert.Contains("Import pictures", settings);
        Assert.Contains("class=\"picimp\"", settings);
        Assert.Contains("id=\"picimport\"", settings);
        Assert.Contains("Remove imported pictures", settings);
        Assert.Contains("Live folder (fallback)", settings);
        // [2026-12-03] pictures are a visible, optional part of Setup's card step (not hidden under Import cards)
        Assert.Contains("Import pictures from Server Infinite", setup);
        Assert.Contains("<section class=\"picbox\" id=\"s-picbox\">", setup);
        Assert.Contains("id=\"s-picimport\"", setup);
        Assert.DoesNotContain("<summary>Pictures from your old card server (optional)</summary>", setup);
        Assert.Contains("mountImageImport($('[data-step=\"card\"] .picimp')", js);
        Assert.Contains("function mountImageImport", js);
        Assert.Contains("api(\"/api/op/images/import\"", js);
        Assert.Contains("api(\"/api/op/images/import/preview\"", js);
        Assert.Contains("api(\"/api/op/images/imported/remove\"", js);
    }
}
