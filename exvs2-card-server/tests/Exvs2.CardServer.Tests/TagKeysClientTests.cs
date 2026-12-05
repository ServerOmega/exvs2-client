using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22 tag keys] A stand-in for the matchmaker's /tag/keys API (exvs2-lobbies docs/TAG-KEYS.md).</summary>
public sealed class FakeTagKeys : HttpMessageHandler
{
    public string Mode { get; set; } = "open";
    public string InviteCode { get; set; } = "INV-ABCD-EFGH-JKMN";
    public bool Old { get; set; }
    public bool Down { get; set; }
    public bool Limited { get; set; }
    public List<string> Issued { get; } = new();
    public HashSet<string> Revoked { get; } = new();
    public HashSet<string> Forgotten { get; } = new();
    public List<string> Calls { get; } = new();
    public List<string> Bodies { get; } = new();
    public string? LastHeader { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.AbsolutePath;
        Calls.Add(req.Method + " " + path);
        LastHeader = req.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.First() : null;
        if (Down) throw new HttpRequestException("down");
        if (Old) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (path.EndsWith("/keys/info")) return Json(200, new JsonObject { ["mode"] = Mode, ["version"] = 1 });
        if (path.EndsWith("/keys/check"))
        {
            var st = LastHeader is null ? "unknown" : Revoked.Contains(LastHeader) ? "revoked" : Forgotten.Contains(LastHeader) || !Issued.Contains(LastHeader) ? "unknown" : "valid";
            return Json(200, new JsonObject { ["state"] = st, ["mode"] = Mode });
        }
        if (path.EndsWith("/keys/register") && req.Method == HttpMethod.Post)
        {
            if (Limited) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            Bodies.Add(body.ToJsonString());
            if (Mode == "legacy-only") return Json(403, new JsonObject { ["ok"] = false, ["error"] = "registration-closed", ["message"] = "closed" });
            var rotating = LastHeader is { } cur && Issued.Contains(cur) && !Revoked.Contains(cur) && !Forgotten.Contains(cur);
            if (Mode == "invite" && !rotating)
            {
                var inv = (string?)body["invite"];
                if (string.IsNullOrEmpty(inv)) return Json(403, new JsonObject { ["ok"] = false, ["error"] = "invite-required", ["message"] = "invite only" });
                if (!string.Equals(inv.Replace(" ", ""), InviteCode, StringComparison.OrdinalIgnoreCase)) return Json(403, new JsonObject { ["ok"] = false, ["error"] = "invite-invalid" });
            }
            var key = "tk1." + Issued.Count.ToString("x12") + ".fake-key-not-real-" + Guid.NewGuid().ToString("N");
            Issued.Add(key);
            return Json(200, new JsonObject { ["ok"] = true, ["key"] = key, ["keyId"] = Issued.Count.ToString("x12") });
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(int status, JsonNode body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}

public class TagKeyClientTests
{
    private const string Tag = "http://mm.test:28090/tag";

    private static async Task<TagKeyResult> Reg(FakeTagKeys f, string? invite = null, string? current = null) =>
        await TagKeyClient.RegisterAsync(new HttpClient(f), Tag, "My shop", invite, current, CancellationToken.None);

    [Fact]
    public async Task OpenServerGivesAKey_LabelAndServerIdZeroAreSent()
    {
        var f = new FakeTagKeys();
        var r = await Reg(f);
        Assert.Equal(TagKeyStatus.Ok, r.Status);
        Assert.True(TagKeyClient.IsOwnKey(r.Key));
        Assert.Equal("POST /tag/keys/register", f.Calls.Single());
        var body = JsonNode.Parse(f.Bodies.Single())!;
        Assert.Equal("My shop", (string?)body["label"]);
        Assert.Equal(0, (int)body["serverId"]!);
        Assert.Null(f.LastHeader);
        Assert.Equal("own-key", r.Word);
    }

    [Fact]
    public async Task InviteOnly_NeedsInvite_ThenBadCode_ThenGoodCode()
    {
        var f = new FakeTagKeys { Mode = "invite" };
        Assert.Equal(TagKeyStatus.NeedsInvite, (await Reg(f)).Status);
        Assert.Equal(TagKeyStatus.InviteInvalid, (await Reg(f, "INV-WRONG")).Status);
        Assert.Equal(TagKeyStatus.Ok, (await Reg(f, f.InviteCode)).Status);
    }

    [Fact]
    public async Task ClosedOldLimitedAndDownServersSaySo()
    {
        Assert.Equal(TagKeyStatus.Closed, (await Reg(new FakeTagKeys { Mode = "legacy-only" })).Status);
        Assert.Equal(TagKeyStatus.Unsupported, (await Reg(new FakeTagKeys { Old = true })).Status);
        Assert.Equal(TagKeyStatus.RateLimited, (await Reg(new FakeTagKeys { Limited = true })).Status);
        Assert.Equal(TagKeyStatus.Unreachable, (await Reg(new FakeTagKeys { Down = true })).Status);
        Assert.Equal("needs-shared-secret", new TagKeyResult(TagKeyStatus.Closed).Word);
        Assert.Equal("needs-shared-secret", new TagKeyResult(TagKeyStatus.Unsupported).Word);
    }

    [Fact]
    public async Task InfoModeReportsOpenInviteAndLegacy_AndNullWhenOldOrDown()
    {
        var http = (FakeTagKeys f) => new HttpClient(f);
        Assert.Equal("open", await TagKeyClient.InfoModeAsync(http(new FakeTagKeys()), Tag, CancellationToken.None));
        Assert.Equal("invite", await TagKeyClient.InfoModeAsync(http(new FakeTagKeys { Mode = "invite" }), Tag, CancellationToken.None));
        Assert.Equal("legacy-only", await TagKeyClient.InfoModeAsync(http(new FakeTagKeys { Mode = "legacy-only" }), Tag, CancellationToken.None));
        Assert.Null(await TagKeyClient.InfoModeAsync(http(new FakeTagKeys { Old = true }), Tag, CancellationToken.None));
        Assert.Null(await TagKeyClient.InfoModeAsync(http(new FakeTagKeys { Down = true }), Tag, CancellationToken.None));
    }

    [Fact]
    public async Task CurrentKeyIsSentToRotate_AndCheckReportsState()
    {
        var f = new FakeTagKeys();
        var first = (await Reg(f)).Key!;
        var http = new HttpClient(f);
        Assert.Equal("valid", await TagKeyClient.CheckAsync(http, Tag, first, CancellationToken.None));
        f.Revoked.Add(first);
        Assert.Equal("revoked", await TagKeyClient.CheckAsync(http, Tag, first, CancellationToken.None));
        Assert.Equal("unknown", await TagKeyClient.CheckAsync(http, Tag, "tk1.000000000099.x", CancellationToken.None));
        Assert.Null(await TagKeyClient.CheckAsync(new HttpClient(new FakeTagKeys { Old = true }), Tag, first, CancellationToken.None));
        var f2 = new FakeTagKeys();
        var k = (await Reg(f2)).Key!;
        await Reg(f2, current: k);
        Assert.Equal(k, f2.LastHeader);
    }

    [Fact]
    public void OwnKeyIsRecognisedByItsPrefix()
    {
        Assert.True(TagKeyClient.IsOwnKey("tk1.abc.def"));
        Assert.True(TagKeyClient.IsOwnKey("  tk1.abc.def "));
        Assert.False(TagKeyClient.IsOwnKey("a-pasted-shared-secret"));
        Assert.False(TagKeyClient.IsOwnKey(null));
    }

    // ---- TagAuthWatch ----

    private sealed class Answer(HttpStatusCode code, string? why) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var m = new HttpResponseMessage(code);
            if (why is not null) m.Headers.TryAddWithoutValidation("X-Tag-Key", why);
            return Task.FromResult(m);
        }
    }

    [Fact]
    public async Task AuthWatchKeepsTheReason_AndAPilotClaimIsNotARejection()
    {
        var w = new TagAuthWatch(new Answer(HttpStatusCode.Unauthorized, "revoked"));
        await new HttpClient(w).GetAsync("http://x/tag/friends/1");
        Assert.True(w.Rejected);
        Assert.Equal("revoked", w.KeyState);

        var p = new TagAuthWatch(new Answer(HttpStatusCode.Forbidden, "pilot-claimed"));
        await new HttpClient(p).GetAsync("http://x/tag/friends/1");
        Assert.False(p.Rejected);
    }

    [Fact]
    public async Task AuthWatchDoesNotTreatAHookRequired403AsARejectedKey()
    {
        var inner = new Hook403();
        var w = new TagAuthWatch(inner);
        var r = await new HttpClient(w).PostAsync("http://x/tag/presence", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.False(w.Rejected);
        Assert.Null(w.KeyState);
    }

    private sealed class Hook403 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var m = new HttpResponseMessage(HttpStatusCode.Forbidden);
            m.Headers.TryAddWithoutValidation(HookReport.ReasonHeader, "missing");
            m.Content = new StringContent("{\"error\":\"hook-required\",\"message\":\"" + HookReject.DefaultMessage + "\"}", System.Text.Encoding.UTF8, "application/json");
            return Task.FromResult(m);
        }
    }

    [Fact]
    public void RejectionMessageMatchesWhy()
    {
        Assert.Equal(TagAuthWatch.NoKeyMessage, TagAuthWatch.MessageFor(false, false, "missing"));
        Assert.Equal(TagAuthWatch.Message, TagAuthWatch.MessageFor(true, false, null));
        Assert.Equal(TagAuthWatch.KeyBlockedMessage, TagAuthWatch.MessageFor(true, true, "revoked"));
        Assert.Equal(TagAuthWatch.KeyRejectedMessage, TagAuthWatch.MessageFor(true, true, "unknown"));
    }

    [Fact]
    public void LiveMatchmakingKnowsWhenItUsesItsOwnKey()
    {
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var mm = new Exvs2.CardServer.Core.Config.MatchmakingConfig { MatchUrl = "http://mm.test:28090/match" };
        Assert.True(new LiveMatchmaking(mm, "tk1.a.b", log).UsingOwnKey);
        Assert.False(new LiveMatchmaking(mm, "shared-secret-value", log).UsingOwnKey);
        Assert.False(new LiveMatchmaking(mm, null, log).UsingOwnKey);
        Assert.Equal(TagAuthWatch.NoKeyMessage, new LiveMatchmaking(mm, null, log).RejectionMessage);
    }

    [Fact]
    public void SetupNoLongerHasATagSecretStep()
    {
        Assert.DoesNotContain("tag", SetupWizard.Steps.Select(s => s.Id));
        Assert.Equal("cabsettings", SetupWizard.Resolve("tag"));
        Assert.Equal("folder", SetupWizard.Migrate(new SetupProgress { Step = "tag" }).Step);   // nothing seen yet in the new steps
        Assert.Throws<Exvs2.CardServer.Http.ApiException>(() =>
            SetupWizard.Validate("tag", new Dictionary<string, string?> { ["s-tag"] = "" }, tagSecretSet: false, relayTokenSet: false, folderCount: 0));
    }
}

public class ClientTagKeysTests
{
    // a port nothing listens on, so the Servers page's own probe fails fast
    private const string Url = "http://127.0.0.1:9/match";

    private static (TestClient C, FakeTagKeys F) With(TestClient c, FakeTagKeys f)
    {
        c.Rt.TagKeys = new ClientTagKeys(c.Rt, f);
        return (c, f);
    }

    private static string LogText(TestClient c) => JsonSerializer.Serialize(c.Rt.Log.Since(0, 5000));

    [Fact]
    public async Task AddingAServerGetsTheClientsOwnKey_SavedWriteOnly_NeverShownOrLogged()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys());
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test A" });
        Assert.Equal("own-key", (string?)r["tagKey"]!["status"]);
        var id = (string)r["id"]!;
        var key = f.Issued.Single();
        Assert.Equal(key, c.Rt.Servers.ReadSecret(id));
        var list = (await c.Get("api/op/servers")).ToJsonString();
        Assert.DoesNotContain(key, list);
        Assert.Contains("own-key", list);
        Assert.DoesNotContain(key, LogText(c));
        Assert.DoesNotContain(key, (await c.Get("api/op/settings")).ToJsonString());
    }

    [Fact]
    public async Task APastedSharedSecretIsKeptAndNeverReplaced()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys());
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test B", tagSecret = "pasted-shared-secret-123" });
        var id = (string)r["id"]!;
        Assert.Empty(f.Calls);
        var again = await c.Post($"api/op/servers/{id}/register", new { });
        Assert.Equal("shared", (string?)again["tagKey"]!["status"]);
        Assert.Empty(f.Calls);
        Assert.Equal("pasted-shared-secret-123", c.Rt.Servers.ReadSecret(id));
        await c.Rt.TagKeys.TickAsync(CancellationToken.None);
        Assert.Equal("pasted-shared-secret-123", c.Rt.Servers.ReadSecret(id));
    }

    [Fact]
    public async Task SwitchToOwnKeySendsTheSharedSecretOnce_AndKeepsItWhenTheServerHasNoKeys()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Mode = "legacy-only" });
        var id = (string)(await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test S", tagSecret = "pasted-shared-secret-456" }))["id"]!;
        var kept = await c.Post($"api/op/servers/{id}/register", new { force = "true" });
        Assert.Equal("shared", (string?)kept["tagKey"]!["status"]);
        Assert.Equal("pasted-shared-secret-456", c.Rt.Servers.ReadSecret(id));
        f.Mode = "open";
        var sw = await c.Post($"api/op/servers/{id}/register", new { force = "true" });
        Assert.Equal("own-key", (string?)sw["tagKey"]!["status"]);
        Assert.Equal("pasted-shared-secret-456", f.LastHeader);
        Assert.True(TagKeyClient.IsOwnKey(c.Rt.Servers.ReadSecret(id)));
        Assert.DoesNotContain("pasted-shared-secret-456", LogText(c));
    }

    [Fact]
    public async Task InviteOnlyServerAsksForTheCode_ThenRegisters()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Mode = "invite" });
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test C" });
        Assert.Equal("needs-invite", (string?)r["tagKey"]!["status"]);
        var id = (string)r["id"]!;
        Assert.False(c.Rt.Servers.HasSecret(id));
        var bad = await c.Post($"api/op/servers/{id}/register", new { invite = "INV-NOPE" });
        Assert.Equal("invite-invalid", (string?)bad["tagKey"]!["status"]);
        var ok = await c.Post($"api/op/servers/{id}/register", new { invite = f.InviteCode });
        Assert.Equal("own-key", (string?)ok["tagKey"]!["status"]);
        Assert.DoesNotContain(f.InviteCode, LogText(c));
    }

    [Fact]
    public async Task ServerWithoutKeysSaysItNeedsASharedSecret()
    {
        await using var tc = await TestClient.Start();
        var (c, _) = With(tc, new FakeTagKeys { Mode = "legacy-only" });
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test D" });
        Assert.Equal("needs-shared-secret", (string?)r["tagKey"]!["status"]);
        var (c2, _) = With(tc, new FakeTagKeys { Old = true });
        var r2 = await c2.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:10/match", label = "Test E" });
        Assert.Equal("needs-shared-secret", (string?)r2["tagKey"]!["status"]);
    }

    [Fact]
    public async Task TickRegistersTheActiveServer_AndReplacesAKeyTheServerForgot_ButNotARevokedOne()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Down = true });
        var e = c.Rt.Servers.Add(Url, "Test F");
        c.Rt.UseServer(e.Id);   // starts a background try; the server is down
        await Task.Delay(300);
        await c.WaitRestart();
        f.Down = false;
        c.Rt.TagKeys = new ClientTagKeys(c.Rt, f);   // fresh backoff
        await c.Rt.TagKeys.TickAsync(CancellationToken.None);
        var first = c.Rt.Servers.ReadSecret(e.Id);
        Assert.True(TagKeyClient.IsOwnKey(first));
        Assert.Equal("own-key", c.Rt.TagKeys.StatusFor(e.Id).Word);

        // nothing to do while the key works
        var calls = f.Calls.Count;
        await c.Rt.TagKeys.TickAsync(CancellationToken.None);
        Assert.Equal(calls, f.Calls.Count);

        // force = rotate: the old key is sent once so the server can replace it
        var st = await c.Rt.TagKeys.EnsureAsync(e.Id, force: true);
        Assert.Equal("own-key", st.Word);
        Assert.Equal(first, f.LastHeader);
        Assert.NotEqual(first, c.Rt.Servers.ReadSecret(e.Id));
    }

    [Fact]
    public async Task StatusWordsComeFromTheLastTry()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Limited = true });
        var e = c.Rt.Servers.Add(Url, "Test G");
        Assert.Equal("none", c.Rt.TagKeys.StatusFor(e.Id).Word);
        Assert.Equal("rate-limited", (await c.Rt.TagKeys.EnsureAsync(e.Id)).Word);
        Assert.Equal("rate-limited", c.Rt.TagKeys.StatusFor(e.Id).Word);
        c.Rt.ClearServerSecret(e.Id);
        Assert.Equal("none", c.Rt.TagKeys.StatusFor(e.Id).Word);
    }

    [Fact]
    public async Task ServersListIncludesKeyModeFromKeysInfo()
    {
        await using var tc = await TestClient.Start();
        var (c, open) = With(tc, new FakeTagKeys());
        var openId = (await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Open" }))["id"]!.GetValue<string>();
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == openId)!;
        Assert.Equal("open", row["keyMode"]!.GetValue<string>());
        Assert.Equal("own-key", row["tagKey"]!["status"]!.GetValue<string>());

        var (c2, _) = With(tc, new FakeTagKeys { Mode = "legacy-only" });
        var legacyId = (await c2.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:11/match", label = "Legacy" }))["id"]!.GetValue<string>();
        var legacy = (await c2.Get("api/op/servers"))["servers"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == legacyId)!;
        Assert.Equal("legacy-only", legacy["keyMode"]!.GetValue<string>());
        Assert.Equal("needs-shared-secret", legacy["tagKey"]!["status"]!.GetValue<string>());

        var (c3, _) = With(tc, new FakeTagKeys { Old = true });
        var oldId = (await c3.Post("api/op/servers/add", new { matchUrl = "http://127.0.0.1:12/match", label = "Old" }))["id"]!.GetValue<string>();
        var older = (await c3.Get("api/op/servers"))["servers"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == oldId)!;
        var mode = older["keyMode"]; Assert.True(mode is null || mode.GetValueKind() == System.Text.Json.JsonValueKind.Null);
        Assert.Equal("needs-shared-secret", older["tagKey"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task InviteAcceptedButSecretFolderUnwritable_ReturnsClearErrorAndDoesNotKeepTheKey()
    {
        if (OperatingSystem.IsWindows()) return; // uses a Unix directory mode to refuse the save
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Mode = "invite" });
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Test W" });
        Assert.Equal("needs-invite", (string?)r["tagKey"]!["status"]);
        var id = (string)r["id"]!;
        var dir = Path.Combine(c.Rt.Config.DataDir, "server-secrets");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var resp = await c.PostRaw($"api/op/servers/{id}/register", new { invite = f.InviteCode });
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            Assert.Contains("secret_store", body);
            Assert.Contains("invite was accepted", body);
            Assert.Contains("save the key", body);
            Assert.False(c.Rt.Servers.HasSecret(id));
            Assert.Single(f.Issued);
            Assert.DoesNotContain(f.Issued.Single(), LogText(c));
            Assert.DoesNotContain(f.InviteCode, LogText(c));
            Assert.Contains("could not be saved", LogText(c));
        }
        finally
        {
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task InviteOnlyServer_CannotBeUsedUntilInviteIsEntered()
    {
        await using var tc = await TestClient.Start();
        var (c, f) = With(tc, new FakeTagKeys { Mode = "invite" });
        var r = await c.Post("api/op/servers/add", new { matchUrl = Url, label = "Invite Lock" });
        var id = (string)r["id"]!;
        Assert.Equal("needs-invite", (string?)r["tagKey"]!["status"]);
        Assert.True(c.Rt.TagKeys.AccessBlocked(id));
        var use = await c.PostRaw($"api/op/servers/{id}/use", new { });
        var body = await use.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, use.StatusCode);
        Assert.Contains("needs_invite", body);
        Assert.Contains(ClientTagKeys.InviteNeededMessage, body);
        Assert.False(c.Rt.Servers.HasSecret(id));
        // the list marks it locked, with the same one-line message, never an invite code
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == id)!;
        Assert.True(row["locked"]!.GetValue<bool>());
        Assert.Equal(ClientTagKeys.InviteNeededMessage, row["lockMessage"]!.GetValue<string>());
        Assert.DoesNotContain(f.InviteCode, body);
        Assert.DoesNotContain(f.InviteCode, row.ToJsonString());

        await c.Post($"api/op/servers/{id}/register", new { invite = f.InviteCode });
        Assert.False(c.Rt.TagKeys.AccessBlocked(id));
        var after = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == id)!;
        Assert.False(after["locked"]?.GetValue<bool>() ?? false);
        Assert.Null(after["lockMessage"]);
        // Use this server is allowed by the invite lock; a test host with no bundled hook may still get hook_required
        var useAfter = await c.PostRaw($"api/op/servers/{id}/use", new { });
        var afterBody = await useAfter.Content.ReadAsStringAsync();
        Assert.DoesNotContain("needs_invite", afterBody);
        Assert.DoesNotContain(f.InviteCode, LogText(c));
        Assert.DoesNotContain(f.InviteCode, afterBody);
    }

    [Fact]
    public async Task TagRefuse_LocksAServerWithNoKey_AndWithholdsTheMatchUrl()
    {
        await using var tc = await TestClient.Start();
        var (c, _) = With(tc, new FakeTagKeys { Mode = "invite" });
        var e = c.Rt.Servers.Add(Url, "Later Invite");
        Assert.False(c.Rt.TagKeys.AccessBlocked(e.Id));
        c.Rt.TagKeys.NoteTagRefused(e.Id);
        Assert.True(c.Rt.TagKeys.AccessBlocked(e.Id));
        Assert.Equal("needs-invite", c.Rt.TagKeys.StatusFor(e.Id).Word);
        Assert.Equal(ClientTagKeys.InviteNeededMessage, c.Rt.TagKeys.StatusFor(e.Id).Message);
        var routed = c.Rt.Parity.RouteTarget(e.Id, matchingTag: true);
        Assert.NotNull(routed);
        Assert.Equal("", routed.Value.Mm.MatchUrl);
        Assert.Null(routed.Value.Secret);
        c.Rt.TagKeys.NoteTagRefused(Url); // same server by URL is a no-op once already locked
        Assert.Equal("needs-invite", c.Rt.TagKeys.StatusFor(e.Id).Word);
    }

}
