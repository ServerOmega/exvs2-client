using System.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Pictures and name lists for the card editor come from the user's own old-server folder at
/// runtime, read-only, image / JSON files only, never outside that folder. Synthetic files only (no game art).</summary>
public class CardImagesTests
{
    private static string Old()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2img-" + Guid.NewGuid().ToString("n")[..10]);
        var www = Path.Combine(root, "mm-server", "wwwroot");
        Directory.CreateDirectory(Path.Combine(www, "images", "mobile_suits"));
        Directory.CreateDirectory(Path.Combine(www, "data", "titles"));
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "1.webp"), new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 });
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "2_1.WEBP"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(www, "images", "notes.txt"), "secret");
        File.WriteAllText(Path.Combine(www, "data", "titles", "Titles.json"), "[{\"Id\":1,\"Value\":\"Ace\"}]");
        File.WriteAllText(Path.Combine(root, "outside.webp"), "x");
        File.WriteAllText(Path.Combine(root, "ServerInfinite.db"), "db");
        return root;
    }

    [Fact]
    public void Folder_can_be_the_old_server_its_wwwroot_or_its_images_folder()
    {
        var root = Old();
        try
        {
            var www = Path.Combine(root, "mm-server", "wwwroot");
            Assert.Equal(www, CardImages.Normalize(Path.Combine(root, "mm-server")));
            Assert.Equal(www, CardImages.Normalize(www));
            Assert.Equal(www, CardImages.Normalize(Path.Combine(www, "images")));
            Assert.Null(CardImages.Normalize(root));
            Assert.Null(CardImages.Normalize(Path.Combine(root, "nope")));
            Assert.Null(CardImages.Normalize(""));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("../outside.webp")]
    [InlineData("mobile_suits/../../../outside.webp")]
    [InlineData("/etc/passwd.png")]
    [InlineData("..\\..\\outside.webp")]
    [InlineData("C:/Windows/x.png")]
    [InlineData("notes.txt")]
    [InlineData("mobile_suits/1.webp.txt")]
    [InlineData("mobile_suits/missing.webp")]
    [InlineData("")]
    public void Unsafe_or_missing_paths_resolve_to_nothing(string rel)
    {
        var root = Old();
        try { Assert.Null(CardImages.Resolve(Path.Combine(root, "mm-server", "wwwroot"), "images", rel, CardImages.ImageExt)); }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Images_resolve_ignoring_case_and_links_out_are_refused()
    {
        var root = Old();
        try
        {
            var www = Path.Combine(root, "mm-server", "wwwroot");
            Assert.EndsWith("1.webp", CardImages.Resolve(www, "images", "mobile_suits/1.webp", CardImages.ImageExt));
            Assert.EndsWith("2_1.WEBP", CardImages.Resolve(www, "images", "MOBILE_SUITS/2_1.webp", CardImages.ImageExt));
            Assert.Null(CardImages.Resolve(www, "images", "titles/Titles.json", CardImages.ImageExt));
            Assert.NotNull(CardImages.Resolve(www, "data", "titles/Titles.json", new[] { ".json" }));
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(www, "images", "mobile_suits", "evil.webp"), Path.Combine(root, "outside.webp"));
                Assert.Null(CardImages.Resolve(www, "images", "mobile_suits/evil.webp", CardImages.ImageExt));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Endpoints_serve_only_images_and_json_under_the_folder_and_found_next_to_the_old_server()
    {
        var root = Old();
        await using var c = await TestClient.Start();
        try
        {
            // nothing set and nothing to find: no pictures (the page shows text tiles)
            Assert.False((await c.Get("api/imagesource"))["available"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/img/mobile_suits/1.webp")).StatusCode);

            // an operator-chosen folder; a folder without images/data is refused
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/imagesource", new { folder = root })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/imagesource", new { folder = "relative/path" })).StatusCode);
            await c.Post("api/op/imagesource", new { folder = Path.Combine(root, "mm-server") });
            var img = await c.Http.GetAsync("api/img/mobile_suits/1.webp");
            Assert.Equal(HttpStatusCode.OK, img.StatusCode);
            Assert.Equal("image/webp", img.Content.Headers.ContentType!.MediaType);
            Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/img/Mobile_Suits/2_1.webp")).StatusCode);
            Assert.Contains("Ace", await c.Http.GetStringAsync("api/catalog/titles/Titles.json"));
            foreach (var bad in new[] { "api/img/notes.txt", "api/img/..%2F..%2Foutside.webp", "api/img/%2E%2E/%2E%2E/outside.webp", "api/catalog/..%2F..%2FServerInfinite.db",
                "api/catalog/titles/Titles.json%00.webp", "api/img/mobile_suits/missing.webp" })
                Assert.NotEqual(HttpStatusCode.OK, (await c.Http.GetAsync(bad)).StatusCode);

            // cleared: found automatically from the old server folder the import read
            await c.Post("api/op/imagesource", new { folder = "" });
            c.Rt.Settings.OldServerFolder = Path.Combine(root, "mm-server");
            var st = await c.Get("api/imagesource");
            Assert.True(st["available"]!.GetValue<bool>());
            Assert.True(st["detected"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/img/mobile_suits/1.webp")).StatusCode);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Detects_the_old_server_next_to_a_game_folder()
    {
        var root = Old();
        try
        {
            var game = Path.Combine(root, "EXVS2IB");
            Directory.CreateDirectory(Path.Combine(game, "_re"));
            Directory.Move(Path.Combine(root, "mm-server"), Path.Combine(game, "_re", "mm-server"));
            Assert.Equal(Path.Combine(game, "_re", "mm-server", "wwwroot"), CardImages.Normalize(Path.Combine(game, "_re", "mm-server")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void No_game_art_ships_with_the_client()
    {
        var asm = typeof(CardImages).Assembly;
        // [2026-11-23] The one picture that ships: the Client's own drawn "EX" icon (tools/make-client-icon.py, the same file
        // as src/Exvs2.Client/tray.png), the VS Mobile look's header logo. Not game art.
        Assert.Equal(File.ReadAllBytes(Path.Combine(RepoRoot(), "src", "Exvs2.Client", "tray.png")), ClientWeb.Asset("exvs2-icon.png"));
        Assert.DoesNotContain(asm.GetManifestResourceNames().Where(n => n != "Exvs2.CardServer.Web.wwwroot.exvs2-icon.png"), n => n.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || n.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || n.Contains("MobileSuits.json", StringComparison.OrdinalIgnoreCase));
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}
