using System.IO.Compression;
using System.Net;
using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Class plates read from the player's own .fhm2d packs. Every pack here is made up by the test
/// (solid colors), never game art.</summary>
public sealed class ClassPlatesTests
{
    // Builds a pack the way the game lays one out: header, raw-deflate directory, then the items' chunks.
    internal static byte[] MakePack(IReadOnlyList<byte[]> items, bool compressDir = true, int chunk = 65536)
    {
        var dir = new MemoryStream(); var bw = new BinaryWriter(dir);
        bw.Write(new byte[0x18]); bw.Write(1); bw.Write(1); bw.Write(1);                   // 1 section
        bw.Write(new byte[16]); bw.Write((long)items.Sum(i => i.Length)); bw.Write(0x10); bw.Write(items.Count);
        for (int i = 0; i < items.Count; i++) { bw.Write(0); bw.Write(0L); }                 // 12 bytes per item
        var chunks = new List<byte[]>();
        foreach (var it in items)
        {
            var parts = new List<byte[]>();
            for (int o = 0; o < it.Length || (o == 0 && it.Length == 0); o += chunk) parts.Add(it.AsSpan(o, Math.Min(chunk, it.Length - o)).ToArray());
            bw.Write(0L); bw.Write((long)it.Length); bw.Write(0L); bw.Write(1); bw.Write(parts.Count); bw.Write(new byte[12]);   // 44-byte record
            var flags = new byte[(parts.Count + 7) / 8];
            var stored = new List<byte[]>();
            for (int c = 0; c < parts.Count; c++)
            {
                bool z = c % 2 == 0;                                                         // mix packed and plain chunks
                if (z) flags[c / 8] |= (byte)(1 << (c % 8));
                stored.Add(z ? Deflate(parts[c]) : parts[c]);
            }
            bw.Write(flags);
            foreach (var s in stored) bw.Write((long)s.Length);
            chunks.AddRange(stored);
        }
        bw.Write(new byte[16]);
        var meta = dir.ToArray();
        var comp = compressDir ? Deflate(meta) : Array.Empty<byte>();
        var body = chunks.SelectMany(x => x).ToArray();
        var outp = new MemoryStream(); var w = new BinaryWriter(outp);
        w.Write(new byte[] { 0xB9, 0xB7, 0xB2, 0xCD }); w.Write(0); w.Write(0x10002); w.Write(0);
        long total = 0x30 + (compressDir ? comp.Length : meta.Length) + body.Length;
        w.Write(total); w.Write((long)meta.Length); w.Write((long)comp.Length); w.Write(0L);
        w.Write(compressDir ? comp : meta); w.Write(body);
        return outp.ToArray();
    }

    static byte[] Deflate(byte[] b) { var m = new MemoryStream(); using (var z = new DeflateStream(m, CompressionLevel.Fastest, true)) z.Write(b); return m.ToArray(); }

    internal static byte[] MakeTexture(string name, int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a; }
        var t = new byte[0xB0];
        BitConverter.GetBytes(px.Length).CopyTo(t, 0);
        Encoding.ASCII.GetBytes("46XT" + name).CopyTo(t, 0x40);
        BitConverter.GetBytes(w).CopyTo(t, 0x84); BitConverter.GetBytes(h).CopyTo(t, 0x88);
        BitConverter.GetBytes(1).CopyTo(t, 0x8c); BitConverter.GetBytes(Fhm2Pack.FormatBgra8).CopyTo(t, 0x90);
        BitConverter.GetBytes(px.Length).CopyTo(t, 0xa4); Encoding.ASCII.GetBytes(" XET").CopyTo(t, 0xa8);
        return px.Concat(t).ToArray();
    }

    [Fact]
    public void Pack_reader_reads_items_across_packed_and_plain_chunks_and_finds_textures()
    {
        var big = MakeTexture("ms_test_big", 300, 132, 1, 2, 3);                              // > 64 KiB: 3 chunks
        var small = MakeTexture("rank_class_02", 8, 4, 10, 20, 30);
        foreach (var compressDir in new[] { true, false })
        {
            var items = Fhm2Pack.Items(MakePack(new[] { big, small, new byte[] { 1, 2, 3 } }, compressDir));
            Assert.NotNull(items);
            Assert.Equal(new[] { big.Length, small.Length, 3 }, items!.Select(i => i.Length));
            Assert.Equal(big, items[0]);
            var t = Assert.Single(Fhm2Pack.Textures(items[1]));
            Assert.Equal(("rank_class_02", 8, 4, Fhm2Pack.FormatBgra8, 8 * 4 * 4), (t.Name, t.Width, t.Height, t.Format, t.Pixels.Length));
            Assert.Equal(new byte[] { 10, 20, 30, 255 }, t.Pixels[..4]);
        }
    }

    [Fact]
    public void Broken_or_foreign_files_are_refused_without_throwing()
    {
        var good = MakePack(new[] { MakeTexture("a", 2, 2, 0, 0, 0) });
        Assert.Null(Fhm2Pack.Items(Array.Empty<byte>()));
        Assert.Null(Fhm2Pack.Items(Encoding.ASCII.GetBytes("not a pack at all, just some text that is long enough")));
        Assert.Null(Fhm2Pack.Items(good[..^1]));                                             // size in the header no longer matches
        var wrongFormat = (byte[])good.Clone(); wrongFormat[8] = 3;
        Assert.Null(Fhm2Pack.Items(wrongFormat));
        var junk = (byte[])good.Clone(); for (int i = 0x30; i < junk.Length; i++) junk[i] ^= 0x5A;
        Assert.Null(Fhm2Pack.Items(junk));
        Assert.Empty(Fhm2Pack.Textures(new byte[] { 0x34, 0x36, 0x58, 0x54 }));
    }

    [Fact]
    public void Png_writer_makes_a_valid_rgba_png()
    {
        var png = PngWriter.FromBgra(2, 1, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal("IEND", Encoding.ASCII.GetString(png, png.Length - 8, 4));
        // the pixel row comes back as RGBA after inflating IDAT
        int idat = png.AsSpan().IndexOf(Encoding.ASCII.GetBytes("IDAT"));
        int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idat - 4));
        using var z = new ZLibStream(new MemoryStream(png, idat + 4, len), CompressionMode.Decompress);
        var raw = new MemoryStream(); z.CopyTo(raw);
        Assert.Equal(new byte[] { 0, 3, 2, 1, 4, 7, 6, 5, 8 }, raw.ToArray());
    }

    static string FakeGameFolder(string root, bool withPlates, string packName = "0x12345678.fhm2d")
    {
        var game = Path.Combine(root, "game"); var packs = Path.Combine(game, "data", "x64", "dplcache_release");
        Directory.CreateDirectory(packs);
        File.WriteAllBytes(Path.Combine(packs, "0x00000001.fhm2d"), MakePack(new[] { MakeTexture("something_else", 4, 4, 9, 9, 9) }));
        File.WriteAllText(Path.Combine(packs, "0x00000002.fhm2d"), "not a pack");
        if (withPlates)
            File.WriteAllBytes(Path.Combine(packs, packName), MakePack(Enumerable.Range(0, ClassPlates.Count)
                .Select(c => MakeTexture(ClassPlates.TextureName(c), 224, 76, (byte)(40 * c), 80, 160)).ToList()));
        return game;
    }

    [Fact]
    public void Plates_are_found_by_name_in_any_pack_and_cached_as_png()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-plates-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var none = ClassPlates.For(Path.Combine(root, "data-none"));
            Assert.False(none.ExtractNow(new[] { FakeGameFolder(Path.Combine(root, "a"), withPlates: false) }));
            Assert.False(none.Ready);
            Assert.Null(none.PathOf(1));

            var cp = ClassPlates.For(data);
            Assert.True(cp.ExtractNow(new[] { "", Path.Combine(root, "missing"), FakeGameFolder(Path.Combine(root, "b"), withPlates: true) }));
            Assert.True(cp.Ready);
            Assert.Equal(Path.Combine(data, "game-art", "grades"), cp.Folder);
            for (int c = 0; c < ClassPlates.Count; c++)
            {
                var f = cp.PathOf(c)!;
                Assert.Equal($"class_{c}.png", Path.GetFileName(f));
                var png = File.ReadAllBytes(f);
                Assert.Equal(224, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
                Assert.Equal(76, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
            }
            Assert.Null(cp.PathOf(5)); Assert.Null(cp.PathOf(-1));
            Assert.Equal(new[] { "rank_class_01", "rank_class_05" }, new[] { ClassPlates.TextureName(0), ClassPlates.TextureName(4) });
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Plate_endpoints_say_not_ready_and_404_without_game_files()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var st = await c.Get("api/classplates");
        Assert.False(st["ready"]!.GetValue<bool>());
        using var miss = await c.Http.GetAsync("api/classplate/1");
        Assert.Equal(HttpStatusCode.NotFound, miss.StatusCode);
    }

    [Fact]
    public void Players_page_uses_the_plate_when_ready_and_falls_back_to_the_drawn_chip()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("PL_PLATES = !!(await api(\"/api/classplates\")).ready;", js);
        Assert.Contains("src: `/api/classplate/${p.classId}`", js);
        Assert.Contains("img.addEventListener(\"error\", () => art.replaceWith(classChip(p.classId, g)), { once: true });", js);
        Assert.Contains("plLoadPlates()", js);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains(".plplate b {", css);
    }
}
