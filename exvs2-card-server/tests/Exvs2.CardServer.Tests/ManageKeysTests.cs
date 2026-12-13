using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] A stand-in for a matchmaker that caps the keys per address and lets the caller list and remove them
/// (GET /tag/keys/mine, POST /tag/keys/revoke, POST /tag/keys/register).</summary>
public sealed class FakeKeyHost : HttpMessageHandler
{
    public sealed record Row(string Id, string Name, DateTime? LastSeen, bool InUse);
    public int Cap { get; set; } = 3;
    public bool Old { get; set; }
    public bool BareRateLimit { get; set; }
    public List<Row> Rows { get; } = new();
    public Dictionary<string, string> Secrets { get; } = new();   // key -> id
    public List<string> Calls { get; } = new();
    public List<string?> Headers { get; } = new();
    public List<string> Bodies { get; } = new();
    private int _n;

    public string Add(string name, DateTime? lastSeen = null, bool inUse = false)
    {
        var id = (++_n).ToString("x12");
        var key = "tk1." + id + ".fake-secret-not-real-" + Guid.NewGuid().ToString("N");
        Rows.Add(new Row(id, name, lastSeen, inUse));
        Secrets[key] = id;
        return key;
    }

    private static HttpResponseMessage Json(int status, JsonNode body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.AbsolutePath;
        Calls.Add(req.Method + " " + path);
        var header = req.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.First() : null;
        Headers.Add(header);
        if (Old) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var current = header is not null && Secrets.TryGetValue(header, out var cid) && Rows.Any(r => r.Id == cid) ? cid : null;
        if (path.EndsWith("/keys/info")) return Json(200, new JsonObject { ["mode"] = "open", ["version"] = 1 });
        if (path.EndsWith("/keys/register"))
        {
            if (BareRateLimit) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (current is null && Rows.Count >= Cap)
                return Json(429, new JsonObject { ["ok"] = false, ["error"] = "source-full", ["message"] = "Too many card server keys were registered from this address. Ask the operator." });
            return Json(200, new JsonObject { ["ok"] = true, ["key"] = Add("EXVS2 Client", DateTime.UtcNow), ["keyId"] = _n.ToString("x12") });
        }
        if (path.EndsWith("/keys/mine"))
        {
            var arr = new JsonArray(Rows.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id, ["name"] = r.Name, ["createdUtc"] = DateTime.UtcNow.AddDays(-9), ["lastSeenUtc"] = r.LastSeen, ["current"] = r.Id == current, ["inUse"] = r.InUse,
            }).ToArray());
            return Json(200, new JsonObject { ["ok"] = true, ["keys"] = arr, ["max"] = Cap });
        }
        if (path.EndsWith("/keys/revoke"))
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            Bodies.Add(body.ToJsonString());
            var ids = body["ids"]!.AsArray().Select(x => (string)x!).ToList();
            var force = (bool?)body["includeInUse"] ?? false;
            int revoked = 0, busy = 0, cur = 0;
            foreach (var id in ids)
            {
                var row = Rows.FirstOrDefault(r => r.Id == id);
                if (row is null) continue;
                if (row.Id == current) { cur++; continue; }
                if (row.InUse && !force) { busy++; continue; }
                Rows.Remove(row); revoked++;
            }
            return Json(200, new JsonObject { ["ok"] = true, ["revoked"] = revoked, ["skippedInUse"] = busy, ["skippedCurrent"] = cur, ["notFound"] = 0, ["remaining"] = Rows.Count });
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

public class ManageKeysClientTests
{
    private const string Tag = "http://mm.test:28090/tag";
    private const string Line = "This server has too many keys from your address. Open Manage my keys to remove old ones.";

    [Fact]
    public async Task SourceFull429_IsTold_ApartFromABareRateLimit()
    {
        var f = new FakeKeyHost { Cap = 1 }; f.Add("old");
        var full = await TagKeyClient.RegisterAsync(new HttpClient(f), Tag, "x", null, null, CancellationToken.None);
        Assert.Equal(TagKeyStatus.SourceFull, full.Status);
        Assert.Equal("source-full", full.Word);
        Assert.Equal(Line, full.Message);
        Assert.Equal(Line, ClientTagKeys.Explain(full));
        var bare = await TagKeyClient.RegisterAsync(new HttpClient(new FakeKeyHost { BareRateLimit = true }), Tag, "x", null, null, CancellationToken.None);
        Assert.Equal(TagKeyStatus.RateLimited, bare.Status);
        Assert.Equal("rate-limited", bare.Word);
    }

    [Fact]
    public async Task ListAndRevoke_SendOnlyAnOwnKey_AndParseTheRows()
    {
        var f = new FakeKeyHost { Cap = 5 };
        var mine = f.Add("EXVS2 Client", DateTime.UtcNow);
        f.Add("EXVS2 Client", DateTime.UtcNow.AddDays(-8));
        var http = new HttpClient(f);
        var all = await TagKeyClient.ListOwnAsync(http, Tag, mine, CancellationToken.None);
        Assert.Equal(TagKeyClient.OwnKeysStatus.Ok, all.Status);
        Assert.Equal(2, all.Keys.Count);
        Assert.Single(all.Keys, k => k.Current);
        Assert.Equal(5, all.Max);
        Assert.Equal(mine, f.Headers.Last());
        await TagKeyClient.ListOwnAsync(http, Tag, "a-pasted-shared-secret", CancellationToken.None);
        Assert.Null(f.Headers.Last());   // a shared secret is never sent to this endpoint
        var gone = await TagKeyClient.RevokeOwnAsync(http, Tag, mine, all.Keys.Select(k => k.Id).ToList(), false, CancellationToken.None);
        Assert.Equal(1, gone.Revoked);
        Assert.Equal(1, gone.SkippedCurrent);
        var body = JsonNode.Parse(f.Bodies.Single())!;
        Assert.False((bool)body["includeInUse"]!);
        Assert.Equal(2, body["ids"]!.AsArray().Count);
    }

    [Fact]
    public async Task OlderOrDownServers_AreToldApart()
    {
        Assert.Equal(TagKeyClient.OwnKeysStatus.Unsupported, (await TagKeyClient.ListOwnAsync(new HttpClient(new FakeKeyHost { Old = true }), Tag, null, CancellationToken.None)).Status);
        Assert.Equal(TagKeyClient.OwnKeysStatus.Unsupported, (await TagKeyClient.RevokeOwnAsync(new HttpClient(new FakeKeyHost { Old = true }), Tag, null, new[] { "a" }, false, CancellationToken.None)).Status);
    }
}

public class ManageKeysWebTests
{
    private const string Url = "http://127.0.0.1:9/match";
    private const string Line = "This server has too many keys from your address. Open Manage my keys to remove old ones.";

    private static ClientTagKeys With(TestClient c, FakeKeyHost f) => c.Rt.TagKeys = new ClientTagKeys(c.Rt, f);

    [Fact]
    public async Task StuckAtSourceFull_ShowsThePlainLine_BacksOff_ThenManageKeysFixesItByItself()
    {
        await using var c = await TestClient.Start();
        var f = new FakeKeyHost { Cap = 3 };
        var old = new[] { f.Add("EXVS2 Client", DateTime.UtcNow.AddDays(-9)), f.Add("EXVS2 Client", DateTime.UtcNow.AddDays(-5)), f.Add("EXVS2 Client", DateTime.UtcNow.AddMinutes(-1), inUse: true) };
        With(c, f);
        var add = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test A" });
        var id = (string)add["id"]!;
        Assert.Equal("source-full", (string?)add["tagKey"]!["status"]);
        Assert.Equal(Line, (string?)add["tagKey"]!["message"]);
        Assert.False(c.Rt.Servers.HasSecret(id));

        // asking again at once (Use this server, a page load, the monitor) does not hit the server again
        var registers = f.Calls.Count(x => x.EndsWith("/keys/register"));
        for (var i = 0; i < 5; i++) await c.Rt.TagKeys.EnsureAsync(id);
        await c.Rt.TagKeys.TickAsync(CancellationToken.None);
        Assert.Equal(registers, f.Calls.Count(x => x.EndsWith("/keys/register")));

        // Manage my keys: the list has names and ages, no secrets, nothing marked "This Client" yet
        var list = await c.Get($"api/op/servers/{id}/keys");
        var raw = list.ToJsonString();
        Assert.DoesNotContain("tk1.", raw);
        Assert.Equal(3, list["keys"]!.AsArray().Count);
        Assert.DoesNotContain(list["keys"]!.AsArray(), k => (bool)k!["current"]!);
        Assert.Equal(1, list["keys"]!.AsArray().Count(k => (bool)k!["inUse"]!));

        // "Revoke all unused" = the idle ones; the one used a minute ago stays unless it is ticked by hand
        var idle = list["keys"]!.AsArray().Where(k => !(bool)k!["inUse"]!).Select(k => (string)k!["id"]!).ToList();
        var res = await c.Post($"api/op/servers/{id}/keys/revoke", new { ids = idle, includeInUse = false });
        Assert.Equal(2, (int)res["revoked"]!);
        // ...and registration is retried automatically
        Assert.Equal("own-key", (string?)res["tagKey"]!["status"]);
        Assert.True(TagKeyClient.IsOwnKey(c.Rt.Servers.ReadSecret(id)));
        Assert.DoesNotContain(c.Rt.Servers.ReadSecret(id)!, res.ToJsonString());

        // now this Client's key is marked
        var after = await c.Get($"api/op/servers/{id}/keys");
        Assert.Single(after["keys"]!.AsArray(), k => (bool)k!["current"]!);
        Assert.DoesNotContain("tk1.", after.ToJsonString());
    }

    [Fact]
    public async Task RevokeSelected_CanTakeAKeyInUse_ButNeverThisClientsOwn()
    {
        await using var c = await TestClient.Start();
        var f = new FakeKeyHost { Cap = 5 };
        With(c, f);
        var id = (string)(await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test B" }))["id"]!;
        Assert.Equal("own-key", (string?)(await c.Get("api/op/servers"))["servers"]!.AsArray().Single(s => (string?)s!["id"] == id)!["tagKey"]!["status"]);
        var busy = f.Add("EXVS2 Client", DateTime.UtcNow, inUse: true);
        var busyId = f.Secrets[busy];
        var mine = f.Rows.First(r => r.Id != busyId).Id;

        var soft = await c.Post($"api/op/servers/{id}/keys/revoke", new { ids = new[] { busyId, mine }, includeInUse = false });
        Assert.Equal(0, (int)soft["revoked"]!);
        Assert.Equal(1, (int)soft["skippedInUse"]!);
        Assert.Equal(1, (int)soft["skippedCurrent"]!);
        var hard = await c.Post($"api/op/servers/{id}/keys/revoke", new { ids = new[] { busyId, mine }, includeInUse = true });
        Assert.Equal(1, (int)hard["revoked"]!);
        Assert.Contains(f.Rows, r => r.Id == mine);
        Assert.Equal("own-key", (string?)hard["tagKey"]!["status"]);
    }

    [Fact]
    public async Task OlderServer_SaysSoInOnePlainLine_AndBadRequestsAreRefused()
    {
        await using var c = await TestClient.Start();
        var f = new FakeKeyHost { Old = true };
        With(c, f);
        var id = (string)(await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test C", tagSecret = "pasted-shared-secret-123" }))["id"]!;
        var r = await c.Http.GetAsync($"api/op/servers/{id}/keys");
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal(ClientTagKeys.NoManageMessage, (string?)JsonNode.Parse(await r.Content.ReadAsStringAsync())!["message"]);
        var none = await c.PostRaw($"api/op/servers/{id}/keys/revoke", new { ids = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Equal("pasted-shared-secret-123", c.Rt.Servers.ReadSecret(id));
    }

    [Fact]
    public async Task ManageKeys_IsOperatorOnly()
    {
        await using var c = await TestClient.Start();
        With(c, new FakeKeyHost());
        var id = (string)(await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test D" }))["id"]!;
        // DNS-rebinding: loopback connection but a foreign Host name is not "this PC"
        var req = new HttpRequestMessage(HttpMethod.Get, $"api/op/servers/{id}/keys"); req.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(req)).StatusCode);
        // no CSRF token / foreign origin: the removing POST is refused too
        using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
        var post = await bare.PostAsync($"api/op/servers/{id}/keys/revoke", new StringContent("{\"ids\":[\"a\"]}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [Fact]
    public void TheServersPageHasTheManageKeysButtonAndDialog_WithThePlainWording()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Contains("\"Manage my keys\"", js);
        Assert.Contains(Line, js);
        Assert.Contains("\"source-full\": [\"Too many keys\"", js);
        Assert.Contains("id=\"keysdlg\"", html);
        foreach (var w in new[] { "Revoke selected", "Revoke all unused", "This Client" }) Assert.Contains(w, html + js);
    }
}
