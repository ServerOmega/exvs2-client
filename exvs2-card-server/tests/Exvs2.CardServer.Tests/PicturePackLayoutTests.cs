using System.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 picture packs] The 1.13.5 picture pack moved some pictures to new folders. A picture asked for
/// under the earlier layout is found in the new layout and the other way round, the asked-for path still wins when it
/// exists, and importing the new pack (again) adds no duplicates. Synthetic files only (no game art).</summary>
public class PicturePackLayoutTests : IDisposable
{
    private readonly List<string> _tmp = new();
    public void Dispose() { foreach (var d in _tmp) try { Directory.Delete(d, true); } catch { } }
    private string Tmp(string n) { var p = Path.Combine(Path.GetTempPath(), "exvs2pack-" + Guid.NewGuid().ToString("n")[..8] + n); Directory.CreateDirectory(p); _tmp.Add(p); return p; }

    [Theory]
    [InlineData("mobile_suits/5.webp", "mobilesuit/5_0.webp")]
    [InlineData("mobilesuit/5_0.webp", "mobile_suits/5.webp")]
    [InlineData("navis/7.webp", "navigators/7_0.webp")]
    [InlineData("navis/7_2.webp", "navigators/7_2.webp")]
    [InlineData("navigators/7_0.webp", "navis/7.webp")]
    [InlineData("Badge/3.png", "badge/3.webp")]
    [InlineData("badges/3.webp", "badge/3.webp")]
    [InlineData("badge/3.webp", "Badge/3.png")]
    [InlineData("cost/2000.webp", "common/cost/2000.webp")]
    [InlineData("common/cost/2000.webp", "cost/2000.webp")]
    [InlineData("titles/100.webp", "title/texts/100.webp")]
    [InlineData("title/texts/100.webp", "titles/100.webp")]
    [InlineData("mastery/mobile_suit/4.webp", "mobilesuit/mastery/4.webp")]
    [InlineData("mobilesuit/mastery/4.webp", "mastery/mobile_suit/4.webp")]
    [InlineData("player_level/0/12.webp", "player_level/12.webp")]
    [InlineData("player_level/12.webp", "player_level/0/12.webp")]
    [InlineData("ms_skins/5_1.webp", "mobilesuit/skins/5_1.webp")]
    public void Each_layout_maps_to_the_same_picture_in_the_other(string asked, string other)
    {
        Assert.Contains(other, PicturePackAliases.For(asked));
    }

    [Theory]
    [InlineData("pilots/5_0.webp")]
    [InlineData("mobile_suits/history/self/5_0.webp")]
    [InlineData("mobilesuit/Thumbnail/5.webp")]
    [InlineData("../mobile_suits/5.webp")]
    [InlineData("stages/mini/1.webp")]
    [InlineData("")]
    public void Paths_without_another_layout_have_no_alias(string asked)
    {
        Assert.Empty(PicturePackAliases.For(asked));
    }

    private string NewPack()
    {
        var root = Tmp("new");
        foreach (var (rel, seed) in new[]
        {
            ("mobilesuit/5_0.webp", 5), ("navigators/7_0.webp", 7), ("navigators/7_2.webp", 8), ("badge/3.webp", 3),
            ("common/cost/2000.webp", 2), ("title/texts/100.webp", 1), ("mobilesuit/mastery/4.webp", 4), ("player_level/12.webp", 12),
            ("mobilesuit/skins/5_1.webp", 6),
        })
        {
            var f = Path.Combine(root, "images", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllBytes(f, new byte[] { 0x52, 0x49, 0x46, 0x46, (byte)seed });
        }
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "data", "MobileSuits.json"), "[{\"Id\":5,\"Value\":\"Suit\"}]");
        return root;
    }

    private static async Task<byte> Seed(HttpResponseMessage r) { var b = await r.Content.ReadAsByteArrayAsync(); return b.Length == 5 ? b[4] : (byte)0; }

    [Fact]
    public async Task The_new_picture_pack_is_served_under_the_paths_the_pages_ask_for()
    {
        var root = NewPack();
        await using var c = await TestClient.Start();
        await c.Post("api/op/imagesource", new { folder = root });
        foreach (var (asked, seed) in new[]
        {
            ("mobile_suits/5.webp", 5), ("navis/7.webp", 7), ("navis/7_2.webp", 8), ("Badge/3.png", 3), ("badges/3.webp", 3),
            ("cost/2000.webp", 2), ("titles/100.webp", 1), ("mastery/mobile_suit/4.webp", 4), ("player_level/0/12.webp", 12),
            ("ms_skins/5_1.webp", 6), ("MOBILE_SUITS/5.webp", 5),
        })
        {
            var r = await c.Http.GetAsync("api/img/" + asked);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal((byte)seed, await Seed(r));
        }
        // the new layout's own paths work too
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/img/mobilesuit/5_0.webp")).StatusCode);
        // a picture missing in both layouts is still a 404, and so is a name list path
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/img/mobile_suits/6.webp")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/catalog/mobile_suits/5.webp")).StatusCode);
    }

    [Fact]
    public async Task The_asked_for_path_wins_when_both_layouts_have_the_picture()
    {
        var root = NewPack();
        Directory.CreateDirectory(Path.Combine(root, "images", "mobile_suits"));
        File.WriteAllBytes(Path.Combine(root, "images", "mobile_suits", "5.webp"), new byte[] { 0x52, 0x49, 0x46, 0x46, 99 });
        await using var c = await TestClient.Start();
        await c.Post("api/op/imagesource", new { folder = root });
        Assert.Equal((byte)99, await Seed(await c.Http.GetAsync("api/img/mobile_suits/5.webp")));
        Assert.Equal((byte)5, await Seed(await c.Http.GetAsync("api/img/mobilesuit/5_0.webp")));
    }

    [Fact]
    public async Task An_imported_new_pack_is_accepted_and_importing_it_again_adds_nothing()
    {
        var root = NewPack();
        await using var c = await TestClient.Start();
        Assert.Null(CardImageImport.Validate(root, out _));
        var first = CardImageImport.Run(c.Rt, root);
        Assert.Equal((9, 0), (first.PicturesAdded, first.PicturesSkipped));
        var again = CardImageImport.Run(c.Rt, root);
        Assert.Equal((0, 9), (again.PicturesAdded, again.PicturesSkipped));
        var dest = CardImageImport.PathOf(c.Data);
        Assert.Equal(9, Directory.EnumerateFiles(Path.Combine(dest, "images"), "*", SearchOption.AllDirectories).Count());
        // served from the imported copy under the earlier layout's paths
        Assert.Equal((byte)5, await Seed(await c.Http.GetAsync("api/img/mobile_suits/5.webp")));
        Assert.Equal((byte)3, await Seed(await c.Http.GetAsync("api/img/Badge/3.png")));
    }
}
