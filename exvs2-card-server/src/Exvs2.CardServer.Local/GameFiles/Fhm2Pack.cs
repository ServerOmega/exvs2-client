using System.IO.Compression;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-08] Read-only reader for the game's own .fhm2d pack files (data/x64/dplcache_release), so the Client can show
/// the player's own class plates. Layout, as the game's loader checks it: a 0x30-byte header (signature B9 B7 B2 CD,
/// format 0x00010002 at +8, total file size at +0x10, directory size at +0x18, compressed directory size at +0x20 or 0),
/// a raw-deflate directory (sections, items, then per item a 44-byte record with its size at +8 and chunk count at
/// +0x1c, one "compressed" bit per chunk, and each chunk's stored size), then the chunks back to back. A texture item
/// holds its pixels followed by a trailer: "46XT" + name, width at +0x44, height at +0x48, pixel format at +0x50,
/// pixel byte count 0x40 bytes before the tag. Nothing here writes to the game folder.
/// </summary>
public static class Fhm2Pack
{
    public const int FormatBgra8 = 0x400;
    public sealed record Texture(string Name, int Width, int Height, int Format, byte[] Pixels);

    private const long MaxPackBytes = 64L << 20, MaxItemBytes = 64L << 20;
    private static readonly byte[] Tag = Encoding.ASCII.GetBytes("46XT");

    private static byte[] RawInflate(byte[] b, int off, int len, long max)
    {
        using var src = new MemoryStream(b, off, len, writable: false);
        using var z = new DeflateStream(src, CompressionMode.Decompress);
        var o = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = z.Read(buf, 0, buf.Length)) > 0)
        {
            o.Write(buf, 0, n);
            if (o.Length > max) throw new InvalidDataException("item too large");
        }
        return o.ToArray();
    }

    private static int I32(byte[] b, int at) => at >= 0 && at + 4 <= b.Length ? BitConverter.ToInt32(b, at) : throw new InvalidDataException("short");
    private static long I64(byte[] b, int at) => at >= 0 && at + 8 <= b.Length ? BitConverter.ToInt64(b, at) : throw new InvalidDataException("short");

    /// <summary>True when the first bytes look like a pack (cheap check before reading a whole file).</summary>
    public static bool LooksLikePack(ReadOnlySpan<byte> head) =>
        head.Length >= 12 && head[0] == 0xB9 && head[1] == 0xB7 && head[2] == 0xB2 && head[3] == 0xCD && BitConverter.ToUInt32(head[8..12]) == 0x10002;

    /// <summary>Every item's bytes, in order. Null for anything this reader doesn't understand (never throws).</summary>
    public static List<byte[]>? Items(byte[] b)
    {
        try
        {
            if (b.Length < 0x30 || b.Length > MaxPackBytes || !LooksLikePack(b)) return null;
            if (I64(b, 0x10) != b.Length) return null;
            long metaLen = I64(b, 0x18), compLen = I64(b, 0x20);
            if (metaLen <= 0 || metaLen > 1 << 24 || compLen < 0 || 0x30 + compLen > b.Length) return null;
            var meta = compLen == 0 ? b.AsSpan(0x30, (int)Math.Min(metaLen, b.Length - 0x30)).ToArray() : RawInflate(b, 0x30, (int)compLen, metaLen);
            if (meta.Length != metaLen) return null;
            int nsec = I32(meta, 0x18);
            if (nsec < 0 || nsec > 4096) return null;
            int p = 0x24, nitems = 0;
            for (int s = 0; s < nsec; s++) { nitems += I32(meta, p + 28); p += 32; }
            if (nitems < 0 || nitems > 65536) return null;
            p += nitems * 12;
            int data = 0x30 + (int)(compLen == 0 ? metaLen : compLen);   // the chunks follow the directory as stored
            var items = new List<byte[]>(nitems);
            for (int i = 0; i < nitems; i++)
            {
                long size = I64(meta, p + 8);
                int n = I32(meta, p + 0x1c);
                if (size < 0 || size > MaxItemBytes || n < 0 || n > 4096) return null;
                int flags = p + 0x2c, sizes = flags + (n + 7) / 8;
                var o = new MemoryStream((int)size);
                for (int c = 0; c < n; c++)
                {
                    long cl = I64(meta, sizes + c * 8);
                    if (cl < 0 || data + cl > b.Length) return null;
                    bool packed = (meta[flags + c / 8] & (1 << (c % 8))) != 0;
                    if (packed) o.Write(RawInflate(b, data, (int)cl, MaxItemBytes)); else o.Write(b, data, (int)cl);
                    data += (int)cl;
                }
                if (o.Length != size) return null;
                items.Add(o.ToArray());
                p = sizes + n * 8;
            }
            return data == b.Length ? items : null;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException or OverflowException) { return null; }
    }

    /// <summary>Textures in one item.</summary>
    public static IEnumerable<Texture> Textures(byte[] item)
    {
        var list = new List<Texture>();
        for (int i = item.AsSpan().IndexOf(Tag); i >= 0;)
        {
            if (i >= 0x40 && i + 0x54 <= item.Length)
            {
                int n = i + 4, e = n;
                while (e < item.Length && item[e] != 0 && e - n < 60) e++;
                var name = Encoding.ASCII.GetString(item, n, e - n);
                int w = BitConverter.ToInt32(item, i + 0x44), h = BitConverter.ToInt32(item, i + 0x48), fmt = BitConverter.ToInt32(item, i + 0x50);
                int size = BitConverter.ToInt32(item, i - 0x40), start = i - 0x40 - size;
                if (start >= 0 && w is > 0 and <= 8192 && h is > 0 and <= 8192)
                    list.Add(new Texture(name, w, h, fmt, item.AsSpan(start, size).ToArray()));
            }
            int nx = item.AsSpan(i + 4).IndexOf(Tag);
            i = nx < 0 ? -1 : i + 4 + nx;
        }
        return list;
    }
}

/// <summary>[2026-12-08] Minimal PNG writer (RGBA8, no filter) for pictures the Client makes from the player's own files.</summary>
public static class PngWriter
{
    private static readonly uint[] Crc = MakeCrc();
    private static uint[] MakeCrc()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++) { var c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
        return t;
    }
    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length); s.Write(len);
        var t = Encoding.ASCII.GetBytes(type); s.Write(t); s.Write(data);
        uint c = 0xFFFFFFFF;
        foreach (var x in t) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in data) c = Crc[(c ^ x) & 0xFF] ^ (c >> 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(len, c ^ 0xFFFFFFFF); s.Write(len);
    }
    /// <summary>PNG bytes from top-down BGRA8 pixels.</summary>
    public static byte[] FromBgra(int w, int h, byte[] bgra)
    {
        if (bgra.Length < (long)w * h * 4) throw new ArgumentException("not enough pixels");
        var raw = new byte[(w * 4 + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int o = y * (w * 4 + 1), src = y * w * 4;
            raw[o] = 0;
            for (int x = 0; x < w; x++)
            {
                int d = o + 1 + x * 4, si = src + x * 4;
                raw[d] = bgra[si + 2]; raw[d + 1] = bgra[si + 1]; raw[d + 2] = bgra[si]; raw[d + 3] = bgra[si + 3];
            }
        }
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 6;
        Chunk(ms, "IHDR", ihdr);
        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw);
        Chunk(ms, "IDAT", z.ToArray());
        Chunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }
}
