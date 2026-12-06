using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-06 perf] How the web UI's own files (scripts, styles, fonts, language tables, icons) are sent. Before, every one
/// was sent with <c>Cache-Control: no-store</c>, so each page change downloaded all of them again (about 3 MB and 40 files a
/// page, most of it the fonts). Now each answer carries a tag made from the file's bytes and <c>Cache-Control: no-cache</c>:
/// the web view still asks every time (so a new build is never mixed with an old cached file, the 2026-11-19 problem), but
/// an unchanged file is answered with a short 304 instead of the whole file. Text files are also sent gzip-compressed when the
/// web view accepts it (packed once, then kept), which helps phones and other PCs on the LAN. Pages (HTML) and the API are
/// unchanged and stay <c>no-store</c>.
/// </summary>
public sealed class StaticAssetResult : IResult
{
    private sealed class Meta
    {
        public readonly string ETag;
        public readonly string? GzipETag;
        public readonly byte[]? Gzip;
        public Meta(byte[] bytes, string contentType)
        {
            var hash = Convert.ToHexString(SHA256.HashData(bytes), 0, 12).ToLowerInvariant();
            ETag = "\"" + hash + "\"";
            if (Compressible(contentType) && bytes.Length >= 1024)
            {
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(bytes);
                if (ms.Length < bytes.Length * 9L / 10) { Gzip = ms.ToArray(); GzipETag = "\"" + hash + "-gz\""; }
            }
        }
    }

    private static readonly ConditionalWeakTable<byte[], Meta> Metas = new();
    private readonly byte[] _bytes;
    private readonly string _contentType;

    public StaticAssetResult(byte[] bytes, string contentType) { _bytes = bytes; _contentType = contentType; }

    internal static bool Compressible(string contentType) =>
        contentType.StartsWith("text/", StringComparison.Ordinal) || contentType.StartsWith("application/json", StringComparison.Ordinal) || contentType.StartsWith("image/svg", StringComparison.Ordinal);

    internal static bool AcceptsGzip(HttpRequest r)
    {
        foreach (var v in r.Headers.AcceptEncoding)
        {
            if (v is null) continue;
            foreach (var part in v.Split(','))
            {
                var p = part.Trim();
                if (!p.StartsWith("gzip", StringComparison.OrdinalIgnoreCase)) continue;   // "gzip" or "gzip;q=..."
                var semi = p.IndexOf(';');
                if (semi < 0) return p.Length == 4;
                if (p[..semi].Trim().Length != 4) continue;
                var q = p[(semi + 1)..].Trim();
                if (!q.StartsWith("q=", StringComparison.OrdinalIgnoreCase)) return true;
                return !double.TryParse(q[2..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var qv) || qv > 0;
            }
        }
        return false;
    }

    internal static bool Matches(HttpRequest r, string etag)
    {
        foreach (var v in r.Headers.IfNoneMatch)
        {
            if (v is null) continue;
            foreach (var part in v.Split(','))
            {
                var t = part.Trim();
                if (t.StartsWith("W/", StringComparison.Ordinal)) t = t[2..];
                if (t == "*" || t == etag) return true;
            }
        }
        return false;
    }

    public async Task ExecuteAsync(HttpContext h)
    {
        var meta = Metas.GetValue(_bytes, b => new Meta(b, _contentType));
        var gz = meta.Gzip is not null && AcceptsGzip(h.Request);
        var etag = gz ? meta.GzipETag! : meta.ETag;
        var res = h.Response;
        res.Headers.CacheControl = "no-cache";
        res.Headers.ETag = etag;
        if (meta.Gzip is not null) res.Headers.Vary = "Accept-Encoding";
        if (Matches(h.Request, etag)) { res.StatusCode = StatusCodes.Status304NotModified; return; }
        var body = gz ? meta.Gzip! : _bytes;
        res.ContentType = _contentType;
        if (gz) res.Headers.ContentEncoding = "gzip";
        res.ContentLength = body.Length;
        if (HttpMethods.IsHead(h.Request.Method)) return;
        await res.Body.WriteAsync(body, h.RequestAborted);
    }
}
