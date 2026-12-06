using System.Net;
using System.Net.Http.Headers;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 perf] The web UI's own files are tagged and revalidated (304) instead of re-sent with no-store; pages and the API keep no-store.</summary>
public class StaticAssetsTests
{
    [Fact]
    public async Task Scripts_styles_and_fonts_answer_304_when_unchanged_and_never_skip_revalidation()
    {
        await using var c = await TestClient.Start();
        foreach (var name in new[] { "app.js", "app.css", "room.js", "i18n/en.json", "fonts/MPLUS1p-Regular.woff2", "exvs2-icon.png" })
        {
            var r = await c.Http.GetAsync(name);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.True(r.Headers.CacheControl!.NoCache, name);
            Assert.False(r.Headers.CacheControl!.NoStore, name);
            var tag = r.Headers.ETag;
            Assert.NotNull(tag);
            var body = await r.Content.ReadAsByteArrayAsync();
            Assert.Equal(ClientWeb.Asset(name.Replace('/', '.'))!.Length, body.Length);

            using var again = new HttpRequestMessage(HttpMethod.Get, name);
            again.Headers.IfNoneMatch.Add(tag!);
            var r2 = await c.Http.SendAsync(again);
            Assert.Equal(HttpStatusCode.NotModified, r2.StatusCode);
            Assert.Empty(await r2.Content.ReadAsByteArrayAsync());

            using var other = new HttpRequestMessage(HttpMethod.Get, name);
            other.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"0000\""));
            Assert.Equal(HttpStatusCode.OK, (await c.Http.SendAsync(other)).StatusCode);
        }
    }

    [Fact]
    public async Task Text_files_are_gzipped_only_when_accepted_and_unpack_to_the_same_bytes()
    {
        await using var c = await TestClient.Start();
        using var gz = new HttpRequestMessage(HttpMethod.Get, "app.js");
        gz.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        var r = await c.Http.SendAsync(gz);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("gzip", r.Content.Headers.ContentEncoding);
        Assert.Contains("Accept-Encoding", r.Headers.Vary);
        await using (var s = new System.IO.Compression.GZipStream(await r.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress))
        using (var ms = new MemoryStream()) { await s.CopyToAsync(ms); Assert.Equal(ClientWeb.Asset("app.js"), ms.ToArray()); }

        var plain = await c.Http.GetAsync("app.js");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.NotEqual(r.Headers.ETag!.Tag, plain.Headers.ETag!.Tag);

        using var refused = new HttpRequestMessage(HttpMethod.Get, "app.js");
        refused.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip", 0));
        Assert.Empty((await c.Http.SendAsync(refused)).Content.Headers.ContentEncoding);

        // fonts are already packed: never gzipped
        using var font = new HttpRequestMessage(HttpMethod.Get, "fonts/MPLUS1p-Regular.woff2");
        font.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        Assert.Empty((await c.Http.SendAsync(font)).Content.Headers.ContentEncoding);
    }

    [Fact]
    public async Task Pages_and_the_api_stay_no_store()
    {
        await using var c = await TestClient.Start();
        foreach (var name in new[] { "home", "api/status" })
        {
            var r = await c.Http.GetAsync(name);
            Assert.True(r.Headers.CacheControl?.NoStore == true, name);
            Assert.Null(r.Headers.ETag);
        }
    }

    [Fact]
    public void Embedded_files_are_read_once()
    {
        Assert.Same(ClientWeb.Asset("app.js"), ClientWeb.Asset("app.js"));
        Assert.Null(ClientWeb.Asset("no-such-file.js"));
    }
}
