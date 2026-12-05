using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.AdminProto.Http;
using Exvs2.CardServer.AdminProto.Store;

namespace Exvs2.CardServer.AdminProto.Tests;

/// <summary>Test-side owner client: signs in with a card's keys and signs every request (docs/ADMIN-API.md §2).</summary>
internal sealed class OwnerSession
{
    private readonly HttpClient _http;
    public required string SessionId { get; init; }
    public required int CardId { get; init; }
    public required byte[] Key { get; init; }
    public Func<long> Clock { get; init; } = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public OwnerSession(HttpClient http) => _http = http;

    public static async Task<(HttpStatusCode, JsonNode?, OwnerSession?)> SignIn(HttpClient http, string accessCode, string chipId, Func<long>? clock = null,
        Func<JsonNode, JsonNode>? tamperChallenge = null)
    {
        var k = OwnerCrypto.CardKey(accessCode, chipId);
        var (_, ch) = await Post(http, "auth/challenge", new { lookup = OwnerCrypto.Lookup(k) });
        if (tamperChallenge is not null) ch = tamperChallenge(ch!);
        string id = (string)ch!["challengeId"]!, nonce = (string)ch["nonce"]!, server = (string)ch["serverId"]!;
        var cn = OwnerCrypto.RandomB64(16);
        var proof = OwnerCrypto.B64Url(OwnerCrypto.Proof(k, server, id, nonce, cn));
        using var res = await http.PostAsync("auth/session", Json(new { challengeId = id, clientNonce = cn, proof }));
        var text = await res.Content.ReadAsStringAsync();
        var node = JsonNode.Parse(text);
        if (!res.IsSuccessStatusCode) return (res.StatusCode, node, null);
        var sk = OwnerCrypto.SessionKey(k, server, id, nonce, cn);
        // The server proves it knows the card key too: the response is signed with the new session key.
        var expected = OwnerCrypto.Sign(sk, OwnerCrypto.ResponseString(200, cn, OwnerCrypto.Sha256Hex(Encoding.UTF8.GetBytes(text))));
        Assert.Equal(expected, res.Headers.GetValues("X-EXVS2-Signature").Single());
        return (res.StatusCode, node, new OwnerSession(http) { SessionId = (string)node!["sessionId"]!, CardId = (int)node["cardId"]!, Key = sk, Clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds()) });
    }

    public static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<(HttpStatusCode, JsonNode?)> Post(HttpClient http, string path, object body)
    {
        using var res = await http.PostAsync(path, Json(body));
        var t = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, t.Length == 0 ? null : JsonNode.Parse(t));
    }

    public HttpRequestMessage Build(HttpMethod m, string path, object? body = null, long? ts = null, string? nonce = null)
    {
        var r = new HttpRequestMessage(m, path);
        var bytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        if (body is not null) r.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
        var t = ts ?? Clock();
        var n = nonce ?? OwnerCrypto.RandomB64(16);
        var target = new Uri(_http.BaseAddress!, path).PathAndQuery;
        var sig = OwnerCrypto.Sign(Key, OwnerCrypto.RequestString(m.Method, target, t, n, OwnerCrypto.Sha256Hex(bytes)));
        r.Headers.TryAddWithoutValidation("Authorization", $"EXVS2-Card session={SessionId}, ts={t}, nonce={n}, sig={sig}");
        r.Headers.Add("X-Admin-Client", "tests/1");
        r.Options.Set(new HttpRequestOptionsKey<string>("nonce"), n);
        return r;
    }

    public async Task<(HttpStatusCode, JsonNode?)> Send(HttpRequestMessage r)
    {
        using var res = await _http.SendAsync(r);
        var text = await res.Content.ReadAsStringAsync();
        if (res.Headers.TryGetValues("X-EXVS2-Signature", out var sigs) && r.Options.TryGetValue(new HttpRequestOptionsKey<string>("nonce"), out var n))
            Assert.Equal(OwnerCrypto.Sign(Key, OwnerCrypto.ResponseString((int)res.StatusCode, n, OwnerCrypto.Sha256Hex(Encoding.UTF8.GetBytes(text)))), sigs.Single());
        else if (res.IsSuccessStatusCode) Assert.Fail("A successful owner response must be signed.");
        return (res.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    public Task<(HttpStatusCode, JsonNode?)> Get(string path) => Send(Build(HttpMethod.Get, path));
    public Task<(HttpStatusCode, JsonNode?)> Post(string path, object? body = null) => Send(Build(HttpMethod.Post, path, body ?? new { }));
    public Task<(HttpStatusCode, JsonNode?)> Delete(string path) => Send(Build(HttpMethod.Delete, path));
}

/// <summary>The real Kestrel host (operator + owner listeners on 127.0.0.1, random ports) with a controllable clock.</summary>
public sealed class HttpTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-admin-test-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new() { Now = DateTimeOffset.UtcNow };
    private AdminHostHandle _h = null!;
    private HttpClient _admin = null!, _owner = null!;
    private string _token = "";
    private AdminStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = AdminStore.CreateDemo(_time.Now);
        _h = AdminHost.Build(new AdminHostOptions(_dir, "http://127.0.0.1:0", Demo: true, OwnerUrl: "http://127.0.0.1:0"), _store, _time);
        await _h.App.StartAsync();
        _token = File.ReadAllText(Path.Combine(_dir, TokenFile.FileName));
        _admin = new HttpClient { BaseAddress = new Uri(_h.AdminAddress + "/admin/v1/") };
        _owner = new HttpClient { BaseAddress = new Uri(_h.OwnerAddress + "/owner/v1/") };
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose(); _owner.Dispose();
        await _h.App.StopAsync();
        await _h.App.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private long Clock() => _time.Now.ToUnixTimeSeconds();
    private Task<(HttpStatusCode, JsonNode?, OwnerSession?)> SignIn(int cardId) =>
        OwnerSession.SignIn(_owner, _store.Cards[cardId].AccessCode, _store.Cards[cardId].ChipId, Clock);
    private async Task<OwnerSession> Owner(int cardId) => (await SignIn(cardId)).Item3!;

    private HttpRequestMessage Op(HttpMethod m, string path, object? body = null, bool auth = true)
    {
        var r = new HttpRequestMessage(m, path);
        if (auth) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        r.Headers.Add("X-Admin-Client", "cardctl/test");
        if (body is not null) r.Content = OwnerSession.Json(body);
        return r;
    }

    private static async Task<(HttpStatusCode, JsonNode?)> Send(HttpClient c, HttpRequestMessage r)
    {
        using var res = await c.SendAsync(r);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static string? Err((HttpStatusCode, JsonNode?) r) => (string?)r.Item2?["error"];

    // ------------------------------------------------------------ operator API

    [Fact]
    public async Task Operator_health_needs_no_token_but_everything_else_does()
    {
        var (s, j) = await Send(_admin, Op(HttpMethod.Get, "health", auth: false));
        Assert.Equal((HttpStatusCode.OK, "ok"), (s, (string?)j!["status"]));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(_admin, Op(HttpMethod.Get, "cards", auth: false))).Item1);
        var (cs, cards) = await Send(_admin, Op(HttpMethod.Get, "cards"));
        Assert.Equal((HttpStatusCode.OK, 4), (cs, (int)cards!["total"]!));
    }

    [Theory]
    [InlineData("GET", "cards/1/settings")]
    [InlineData("POST", "cards/1/settings/preview")]
    [InlineData("GET", "cards/1/teams")]
    [InlineData("GET", "cards/1/teams/invitation")]
    [InlineData("POST", "cards/1/teams/preview")]
    [InlineData("GET", "cards/1/friends")]
    [InlineData("POST", "cards/1/friends/preview")]
    public async Task Operator_token_is_refused_on_player_data(string method, string path)
    {
        var r = await Send(_admin, Op(new HttpMethod(method), path, method == "POST" ? new { patch = new { profile = new { playerName = "HACK" } } } : null));
        Assert.Equal((HttpStatusCode.Forbidden, "operator_cannot_edit_cards"), (r.Item1, Err(r)));
        Assert.Equal("ALPHA", _store.Cards[1].Settings.Profile.PlayerName);
    }

    [Fact]
    public async Task Operator_token_does_not_work_on_the_owner_api()
    {
        var r = new HttpRequestMessage(HttpMethod.Get, "cards/1/settings");
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await Send(_owner, r);
        Assert.Equal((HttpStatusCode.Unauthorized, "unauthorized"), (res.Item1, Err(res)));
    }

    [Fact]
    public async Task Each_api_only_answers_on_its_own_listener()
    {
        using var adminOnOwner = new HttpClient { BaseAddress = new Uri(_h.OwnerAddress) };
        Assert.Equal(HttpStatusCode.NotFound, (await Send(adminOnOwner, Op(HttpMethod.Get, "/admin/v1/cards"))).Item1);
        using var ownerOnAdmin = new HttpClient { BaseAddress = new Uri(_h.AdminAddress) };
        Assert.Equal(HttpStatusCode.NotFound, (await Send(ownerOnAdmin, new HttpRequestMessage(HttpMethod.Post, "/owner/v1/auth/challenge") { Content = OwnerSession.Json(new { lookup = "x" }) })).Item1);
    }

    [Fact]
    public async Task Browsers_and_foreign_host_names_are_refused()
    {
        var o = Op(HttpMethod.Get, "cards");
        o.Headers.Add("Origin", "http://example.test");
        Assert.Equal("browser_refused", Err(await Send(_admin, o)));
        var h = Op(HttpMethod.Get, "cards");
        h.Headers.Host = "attacker.example";
        Assert.Equal("bad_host", Err(await Send(_admin, h)));
        var ow = new HttpRequestMessage(HttpMethod.Post, "auth/challenge") { Content = OwnerSession.Json(new { lookup = "x" }) };
        ow.Headers.Add("Origin", "http://example.test");
        Assert.Equal("browser_refused", Err(await Send(_owner, ow)));
    }

    [Fact]
    public async Task Operator_unlock_shows_up_in_the_owners_change_log()
    {
        _store.Cards[1].InUse = true;
        var (s, _) = await Send(_admin, Op(HttpMethod.Post, "cards/1/unlock"));
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.False(_store.Cards[1].InUse);
        var owner = await Owner(1);
        var (_, log) = await owner.Get("cards/1/audit");
        Assert.Equal(("operator", "operator.unlock", "cardctl/test"), ((string?)log![0]!["actor"], (string?)log[0]!["action"], (string?)log[0]!["client"]));
    }

    // ------------------------------------------------------------ owner sign-in

    [Fact]
    public async Task Owner_signs_in_with_card_keys_and_edits_only_their_card()
    {
        var alpha = await Owner(1);
        Assert.Equal(1, alpha.CardId);
        var (ps, preview) = await alpha.Post("cards/1/settings/preview", new { patch = new { profile = new { playerName = "ACE" } } });
        Assert.Equal(HttpStatusCode.OK, ps);
        var (s, applied) = await alpha.Post($"changes/{(string)preview!["previewId"]!}/apply");
        Assert.Equal((HttpStatusCode.OK, true), (s, (bool)applied!["applied"]!));
        var (_, settings) = await alpha.Get("cards/1/settings");
        Assert.Equal("ACE", (string?)settings!["settings"]!["profile"]!["playerName"]);
        var (_, log) = await alpha.Get("cards/1/audit");
        Assert.Equal(("owner", "settings.update"), ((string?)log![0]!["actor"], (string?)log[0]!["action"]));
    }

    [Theory]
    [InlineData("GET", "cards/2")]
    [InlineData("GET", "cards/2/settings")]
    [InlineData("POST", "cards/2/settings/preview")]
    [InlineData("GET", "cards/2/teams")]
    [InlineData("GET", "cards/2/teams/invitation")]
    [InlineData("POST", "cards/2/teams/preview")]
    [InlineData("POST", "cards/2/teams/partner-code")]
    [InlineData("GET", "cards/2/friends")]
    [InlineData("POST", "cards/2/friends/preview")]
    [InlineData("GET", "cards/2/audit")]
    public async Task Another_cards_id_is_403(string method, string path)
    {
        var alpha = await Owner(1);
        var r = await alpha.Send(alpha.Build(new HttpMethod(method), path, method == "POST" ? new { patch = new { profile = new { playerName = "HACK" } }, op = "delete", teamId = 1 } : null));
        Assert.Equal((HttpStatusCode.Forbidden, "not_your_card"), (r.Item1, Err(r)));
        Assert.Equal("BRAVO", _store.Cards[2].Settings.Profile.PlayerName);
    }

    [Fact]
    public async Task A_preview_made_by_one_card_cannot_be_applied_by_another()
    {
        var bravo = await Owner(2);
        var (_, p) = await bravo.Post("cards/2/settings/preview", new { patch = new { profile = new { playerName = "B2" } } });
        var alpha = await Owner(1);
        var r = await alpha.Post($"changes/{(string)p!["previewId"]!}/apply");
        Assert.Equal((HttpStatusCode.Forbidden, "not_your_card"), (r.Item1, Err(r)));
        Assert.Equal((HttpStatusCode.Forbidden, "not_your_card"), ((await alpha.Delete($"changes/{(string)p["previewId"]!}")).Item1, "not_your_card"));
        Assert.Equal("BRAVO", _store.Cards[2].Settings.Profile.PlayerName);
    }

    [Fact]
    public async Task Wrong_keys_and_unknown_cards_fail_the_same_way()
    {
        var wrong = await OwnerSession.SignIn(_owner, _store.Cards[1].AccessCode, "WRONGCHIP");
        var unknown = await OwnerSession.SignIn(_owner, "00000000000000000000", "00000000000000000000000000000000");
        Assert.Equal((HttpStatusCode.Unauthorized, "auth_failed"), (wrong.Item1, (string?)wrong.Item2!["error"]));
        Assert.Equal((HttpStatusCode.Unauthorized, "auth_failed"), (unknown.Item1, (string?)unknown.Item2!["error"]));
    }

    [Fact]
    public async Task Repeated_failed_sign_ins_are_rate_limited()
    {
        for (int i = 0; i < OwnerAuth.MaxFailuresPerMinute; i++) await OwnerSession.SignIn(_owner, "1", "2");
        var r = await SignIn(1); // even the right keys wait out the minute
        Assert.Equal(HttpStatusCode.TooManyRequests, r.Item1);
        _time.Now += TimeSpan.FromSeconds(61);
        Assert.Equal(HttpStatusCode.OK, (await SignIn(1)).Item1);
    }

    [Fact]
    public async Task A_challenge_can_only_be_used_once()
    {
        var k = OwnerCrypto.CardKey(_store.Cards[1].AccessCode, _store.Cards[1].ChipId);
        using var chRes = await _owner.PostAsync("auth/challenge", OwnerSession.Json(new { lookup = OwnerCrypto.Lookup(k) }));
        var ch = JsonNode.Parse(await chRes.Content.ReadAsStringAsync())!;
        string id = (string)ch["challengeId"]!, nonce = (string)ch["nonce"]!, server = (string)ch["serverId"]!;
        var cn = OwnerCrypto.RandomB64(16);
        var body = new { challengeId = id, clientNonce = cn, proof = OwnerCrypto.B64Url(OwnerCrypto.Proof(k, server, id, nonce, cn)) };
        using var first = await _owner.PostAsync("auth/session", OwnerSession.Json(body));
        using var replay = await _owner.PostAsync("auth/session", OwnerSession.Json(body));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (first.StatusCode, replay.StatusCode));
    }

    [Fact]
    public async Task An_expired_challenge_is_refused()
    {
        var r = await OwnerSession.SignIn(_owner, _store.Cards[1].AccessCode, _store.Cards[1].ChipId,
            tamperChallenge: ch => { _time.Now += TimeSpan.FromSeconds(61); return ch; });
        Assert.Equal((HttpStatusCode.Unauthorized, "challenge_expired"), (r.Item1, (string?)r.Item2!["error"]));
    }

    // ------------------------------------------------------------ signed requests

    [Fact]
    public async Task A_replayed_request_is_refused()
    {
        var alpha = await Owner(1);
        var nonce = OwnerCrypto.RandomB64(16);
        long ts = Clock();
        var first = await alpha.Send(alpha.Build(HttpMethod.Get, "cards/1/settings", ts: ts, nonce: nonce));
        var again = await alpha.Send(alpha.Build(HttpMethod.Get, "cards/1/settings", ts: ts, nonce: nonce));
        Assert.Equal(HttpStatusCode.OK, first.Item1);
        Assert.Equal((HttpStatusCode.Unauthorized, "replayed"), (again.Item1, Err(again)));
    }

    [Fact]
    public async Task A_replayed_apply_does_not_write_twice()
    {
        var alpha = await Owner(1);
        var (_, p) = await alpha.Post("cards/1/settings/preview", new { patch = new { bgm = new { playMode = "shuffle" } } });
        var nonce = OwnerCrypto.RandomB64(16);
        var path = $"changes/{(string)p!["previewId"]!}/apply";
        Assert.Equal(HttpStatusCode.OK, (await alpha.Send(alpha.Build(HttpMethod.Post, path, new { }, nonce: nonce))).Item1);
        var again = await alpha.Send(alpha.Build(HttpMethod.Post, path, new { }, nonce: nonce));
        Assert.Equal("replayed", Err(again));
        Assert.Equal(2, _store.Cards[1].Revision);
    }

    [Fact]
    public async Task Old_timestamps_are_refused()
    {
        var alpha = await Owner(1);
        var r = await alpha.Send(alpha.Build(HttpMethod.Get, "cards/1/settings", ts: Clock() - 600));
        Assert.Equal((HttpStatusCode.Unauthorized, "stale_request"), (r.Item1, Err(r)));
    }

    [Fact]
    public async Task An_expired_session_is_refused()
    {
        var alpha = await Owner(1);
        _time.Now += OwnerAuth.SessionLifetime + TimeSpan.FromSeconds(1);
        var r = await alpha.Get("cards/1/settings");
        Assert.Equal((HttpStatusCode.Unauthorized, "session_expired"), (r.Item1, Err(r)));
    }

    [Fact]
    public async Task Tampered_requests_and_logged_out_sessions_are_refused()
    {
        var alpha = await Owner(1);
        var req = alpha.Build(HttpMethod.Post, "cards/1/settings/preview", new { patch = new { profile = new { playerName = "ACE" } } });
        req.Content = OwnerSession.Json(new { patch = new { profile = new { playerName = "EVIL" } } }); // body changed after signing
        Assert.Equal("bad_signature", Err(await alpha.Send(req)));
        var moved = alpha.Build(HttpMethod.Get, "cards/1/settings");
        moved.RequestUri = new Uri("cards/1/teams", UriKind.Relative); // path changed after signing
        Assert.Equal("bad_signature", Err(await alpha.Send(moved)));
        Assert.Equal(HttpStatusCode.NoContent, (await alpha.Post("auth/logout")).Item1);
        Assert.Equal("session_unknown", Err(await alpha.Get("cards/1/settings")));
    }

    [Fact]
    public async Task Team_and_friends_flow_and_the_audit_file_has_no_secrets()
    {
        var charlie = await Owner(3);
        var (_, inv) = await charlie.Get("cards/3/teams/invitation");
        var alpha = await Owner(1);
        var (_, tp) = await alpha.Post("cards/1/teams/preview", new { op = "create", partnerUserId = 5003, invitationCode = (string)inv!["code"]! });
        Assert.Equal(HttpStatusCode.OK, (await alpha.Post($"changes/{(string)tp!["previewId"]!}/apply")).Item1);
        var (_, fp) = await alpha.Post("cards/1/friends/preview", new { op = "accept", pilotIds = new[] { 100000003 } });
        Assert.Equal("accepted", (string?)fp!["outcomes"]![0]!["outcome"]);
        await alpha.Post($"changes/{(string)fp["previewId"]!}/apply");
        // CHARLIE sees ALPHA's team and friend changes in their own change log, because they involve CHARLIE's card.
        var (_, log) = await charlie.Get("cards/3/audit");
        Assert.Contains(log!.AsArray(), e => (string?)e!["action"] == "team.create");

        var audit = File.ReadAllText(Path.Combine(_dir, "audit.jsonl"));
        foreach (var secret in new[] { _token, "FAKECHIP", "FAKEACCESS", "FAKEINVITE", alpha.SessionId, Convert.ToBase64String(alpha.Key) })
            Assert.DoesNotContain(secret, audit);
    }

    [Fact]
    public async Task In_use_lock_over_http()
    {
        await Send(_admin, Op(HttpMethod.Post, "dev/cards/1/in-use/true"));
        var alpha = await Owner(1);
        var (_, p) = await alpha.Post("cards/1/settings/preview", new { patch = new { bgm = new { playMode = "shuffle" } } });
        Assert.Equal("cardInUse", (string?)p!["blockedReason"]);
        var r = await alpha.Post($"changes/{(string)p["previewId"]!}/apply");
        Assert.Equal(((HttpStatusCode)423, "card_in_use"), (r.Item1, Err(r)));
    }

    [Fact]
    public async Task Errors_have_one_shape_and_are_signed()
    {
        var alpha = await Owner(1);
        var r = await alpha.Post("cards/1/settings/preview", new { patch = new { profile = new { playerName = "" } } });
        Assert.Equal(((HttpStatusCode)422, "validation_failed"), (r.Item1, Err(r)));
        Assert.Equal("profile.playerName", (string?)r.Item2!["details"]![0]!["path"]);
        Assert.Equal((HttpStatusCode)501, (await alpha.Post("cards/1/teams/partner-code")).Item1);
        Assert.Equal(HttpStatusCode.NotFound, (await alpha.Post("changes/nope/apply")).Item1);
    }
}

public class HostRulesTests
{
    [Theory]
    [InlineData("http://0.0.0.0:28085")]
    [InlineData("http://192.168.1.10:28085")]
    [InlineData("https://127.0.0.1:28085")]
    [InlineData("not a url")]
    public void Non_loopback_admin_urls_are_refused(string url) =>
        Assert.Throws<InvalidOperationException>(() => LoopbackRules.RequireLoopbackUrl(url));

    [Theory]
    [InlineData("http://127.0.0.1:28085")]
    [InlineData("http://localhost:28085")]
    [InlineData("http://[::1]:28085")]
    public void Loopback_admin_urls_are_fine(string url) => LoopbackRules.RequireLoopbackUrl(url);

    [Fact]
    public void Owner_api_may_listen_on_the_network_but_admin_may_not()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-host-" + Guid.NewGuid().ToString("N"));
        try
        {
            var h = AdminHost.Build(new AdminHostOptions(dir, "http://127.0.0.1:0", false, OwnerUrl: "http://0.0.0.0:0"));
            Assert.NotNull(h.App);
            Assert.Throws<InvalidOperationException>(() => AdminHost.Build(new AdminHostOptions(dir, "http://0.0.0.0:0", false)));
            Assert.Throws<InvalidOperationException>(() => AdminHost.Build(new AdminHostOptions(dir, "http://127.0.0.1:0", false, OwnerUrl: "http://example.com:1")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Token_file_is_created_private_and_reused_and_empty_is_refused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-token-" + Guid.NewGuid().ToString("N"));
        try
        {
            var t1 = TokenFile.LoadOrCreate(dir);
            Assert.True(t1.Length >= 40);
            Assert.Equal(t1, TokenFile.LoadOrCreate(dir));
            var path = Path.Combine(dir, TokenFile.FileName);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            File.WriteAllText(path, "  ");
            Assert.Throws<InvalidOperationException>(() => TokenFile.LoadOrCreate(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Owner_crypto_is_stable_and_case_insensitive()
    {
        var k = OwnerCrypto.CardKey("12345678901234567890", "ABCDEF0123456789ABCDEF0123456789");
        Assert.Equal(k, OwnerCrypto.CardKey(" 12345678901234567890 ", "abcdef0123456789abcdef0123456789"));
        Assert.Equal(22, OwnerCrypto.Lookup(k).Length);
        Assert.NotEqual(OwnerCrypto.Lookup(k), OwnerCrypto.Lookup(OwnerCrypto.CardKey("12345678901234567891", "ABCDEF0123456789ABCDEF0123456789")));
        // Known-answer vector shared with the launcher's tests (same spec, separate code).
        Assert.Equal(CryptoVector.Lookup, OwnerCrypto.Lookup(k));
    }
}

internal static class CryptoVector
{
    public const string Lookup = "7DgzJ4TNca6xK7VpuB5erA";
}
