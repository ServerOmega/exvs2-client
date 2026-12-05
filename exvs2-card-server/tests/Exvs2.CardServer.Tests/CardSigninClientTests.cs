using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20 card sign-in] A Client with only the master list joins a hub's LM with its card: the master list
/// hub row, the pass request to the matchmaker, the hub handshake, and the "no token needed" checks.</summary>
public sealed class CardSigninClientTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cardsignin-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    private static string Www(string f) => File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", f));
    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer"))) d = d.Parent;
        return d!.FullName;
    }
    private static readonly string Fp = new string('A', 42) + "Q";

    private sealed class Json(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task Master_list_hub_row_is_cleaned_and_carries_no_secret()
    {
        var listing = $$$"""
            {"service":"exvs2-master","servers":[
              {"id":"a","name":"Server A","matchUrl":"http://mm.example.net:28080/match","hub":{"host":"hub.example.net","port":48100,"cardSignin":true,"hubKey":"{{{Fp}}}","token":"leak"}},
              {"id":"b","name":"NoKey","matchUrl":"http://b.example.net/match","hub":{"host":"hub.b.example.net","port":48100,"cardSignin":true}},
              {"id":"c","name":"BadHost","matchUrl":"http://c.example.net/match","hub":{"host":"http://evil/x","port":48100,"cardSignin":true,"hubKey":"{{{Fp}}}"}},
              {"id":"d","name":"BadPort","matchUrl":"http://d.example.net/match","hub":{"host":"hub.d.example.net","port":70000}}
            ]}
            """;
        var l = new ClientMasterList(_dir, new Json(listing));
        l.SetUrl("http://master.example.net");
        var r = await l.FetchAsync(default);
        var rows = r.Rows.ToDictionary(x => x.Id);
        Assert.Equal("hub.example.net", rows["a"].Hub!.Host);
        Assert.True(rows["a"].Hub!.CardSignin);
        Assert.Equal(Fp, rows["a"].Hub!.HubKey);
        Assert.False(rows["b"].Hub!.CardSignin);            // card sign-in needs the hub's key fingerprint to pin
        Assert.Null(rows["c"].Hub);
        Assert.Null(rows["d"].Hub);
        Assert.DoesNotContain("leak", System.Text.Json.JsonSerializer.Serialize(r.Rows));
        Assert.Equal("http://mm.example.net:28080", LmSettings.NormalizePassUrl(rows["a"].MatchUrl));
    }

    [Theory]
    [InlineData("http://mm.example.net:28080/match", "http://mm.example.net:28080")]
    [InlineData("https://mm.example.net/", "https://mm.example.net")]
    [InlineData("mm.example.net:28080", "http://mm.example.net:28080")]
    [InlineData("http://mm.example.net/other", null)]
    [InlineData("http://u:p@mm.example.net", null)]
    [InlineData("ftp://mm.example.net", null)]
    [InlineData("", null)]
    public void Pass_url_is_the_matchmakers_address(string raw, string? want) => Assert.Equal(want, LmSettings.NormalizePassUrl(raw));

    [Fact]
    public void Card_mode_validates_without_a_token()
    {
        var s = new LmSettings { Mode = LmMode.Relay, HubHost = "hub.example.net", HubAuth = "card", HubPassUrl = "http://mm.example.net:28080", HubKey = Fp };
        Assert.Null(s.Validate());
        var badKey = s.Clone(); badKey.HubKey = "short"; Assert.Contains("fingerprint", badKey.Validate());
        var noPass = s.Clone(); noPass.HubPassUrl = ""; Assert.Contains("master list", noPass.Validate());
        var badAuth = s.Clone(); badAuth.HubAuth = "magic"; Assert.NotNull(badAuth.Validate());
    }

    [Theory]
    [InlineData("hub 1.2.3.4:48100 unavailable: hub refused the card: pass expired", "Relay not connected: hub refused the card (pass expired)")]
    [InlineData("hub 1.2.3.4:48100 unavailable: the matchmaker refused a hub pass: too many new cards from this address today", "Relay not connected: no hub pass (too many new cards from this address today)")]
    [InlineData("hub 1.2.3.4:48100 unavailable: the matchmaker doesn't sign hub passes (card sign-in is off there)", "Relay not connected: that server doesn't offer card sign-in")]
    [InlineData("hub 1.2.3.4:48100 unavailable: the hub's key doesn't match the master list", "Relay not connected: the hub's key doesn't match the master list")]
    public void Card_problems_are_sorted(string warn, string want) => Assert.Equal(want, LmModule.HubProblemFrom(warn));

    /// <summary>A pretend matchmaker: checks the card's request like Server-Infinite's POST /hub/pass and signs a pass.</summary>
    private sealed class FakeIssuer(ECDsa issuer, Func<string, bool>? allow = null) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls++;
            var req = await r.Content!.ReadFromJsonAsync<PassRequest>(ct);
            var id = CardSignin.CheckRequest(req, DateTimeOffset.UtcNow, out var err);
            if (id is null || allow?.Invoke(id) == false)
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { error = id is null ? err : "card is banned" }) };
            var now = DateTimeOffset.UtcNow;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { pass = CardSignin.IssuePass(issuer, "mm-test", id, now, TimeSpan.FromMinutes(15)), exp = now.AddMinutes(15).ToUnixTimeSeconds() }) };
        }
    }

    private static byte[] OwnerKey(int n) => SHA256.HashData(BitConverter.GetBytes(n));

    [Fact]
    public async Task Client_lists_a_hubs_lms_with_only_its_card()
    {
        using var issuer = CardSignin.NewKey();
        using var hubKey = CardSignin.NewKey();
        var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0),
            TokenFor = _ => TunnelCrypto.TokenBytes("operator-only-token-0123456789"),
            Card = new CardSigninOptions { HubKey = hubKey, IssuerKey = iss => iss == "mm-test" ? issuer : null },
        });
        hub.Start();
        await using var _ = hub;
        var fake = new FakeIssuer(issuer);
        await using var lm = new LmModule(_dir, new LogFeed()) { PassHttp = new HttpClient(fake), CardKeyFor = uid => uid == "card-1" ? OwnerKey(1) : null };
        var card = new LmSettings { HubAuth = "card", HubPassUrl = "http://mm.example.net:28080", HubKey = CardSignin.Fingerprint(CardSignin.PublicKey(hubKey)), HubCardUid = "card-1" };

        var (ok, msg, lms) = await lm.ListHubLmsAsync(default, "127.0.0.1", hub.Port, null, card);
        Assert.True(ok, msg);
        Assert.Contains(lms, x => x.Id == "main");
        Assert.False(lm.RelayTokenSet);                       // no relay token anywhere on this Client

        // the pass is reused for a quick second look (no new matchmaker call)
        Assert.True((await lm.ListHubLmsAsync(default, "127.0.0.1", hub.Port, null, card)).Ok);
        Assert.Equal(1, fake.Calls);

        // wrong pin (not the hub the master list named): refused before any LM is shown
        var pinned = card.Clone(); pinned.HubKey = Fp;
        var bad = await lm.ListHubLmsAsync(default, "127.0.0.1", hub.Port, null, pinned);
        Assert.False(bad.Ok);
        Assert.Contains("master list", bad.Message);

        // a card this Client doesn't hold can't be used
        var notMine = card.Clone(); notMine.HubCardUid = "card-2";
        var nm = await lm.ListHubLmsAsync(default, "127.0.0.1", hub.Port, null, notMine);
        Assert.False(nm.Ok);
    }

    [Fact]
    public async Task Matchmaker_refusal_reaches_the_player()
    {
        using var issuer = CardSignin.NewKey();
        using var hubKey = CardSignin.NewKey();
        var hub = new HubServer(new HubOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = _ => TunnelCrypto.TokenBytes("operator-only-token-0123456789"),
            Card = new CardSigninOptions { HubKey = hubKey, IssuerKey = iss => iss == "mm-test" ? issuer : null } });
        hub.Start();
        await using var _ = hub;
        await using var lm = new LmModule(_dir, new LogFeed()) { PassHttp = new HttpClient(new FakeIssuer(issuer, allow: _ => false)), CardKeyFor = _ => OwnerKey(1) };
        var card = new LmSettings { HubAuth = "card", HubPassUrl = "http://mm.example.net:28080", HubKey = CardSignin.Fingerprint(CardSignin.PublicKey(hubKey)), HubCardUid = "card-1" };
        var r = await lm.ListHubLmsAsync(default, "127.0.0.1", hub.Port, null, card);
        Assert.False(r.Ok);
        Assert.Contains("banned", r.Message);
    }

    [Fact]
    public async Task Saving_card_mode_needs_no_token_and_picks_this_Clients_card()
    {
        await using var c = await TestClient.Start();
        var lm = new { mode = "relay", hubHost = "127.0.0.1", hubPort = 9, detectMs = 0, hubAuth = "card", hubPassUrl = "http://127.0.0.1:28080/match", hubKey = Fp, hubCardUid = "someone-elses-card" };
        // no card on this Client yet: refused with a clear reason (not "needs a token")
        var none = await c.PostRaw("api/op/settings", new { lm, relayToken = "" });
        Assert.Equal(400, (int)none.StatusCode);
        Assert.Contains("hub_card", await none.Content.ReadAsStringAsync());
        // one card: it's the one, whatever uid the request named; no token saved
        var (card, _) = c.Rt.Server!.Context.Cards.Create(Exvs2.CardServer.Core.Security.CardKeys.Derive(FakeCard.Make(2801).AccessCode, FakeCard.Make(2801).ChipId), TestServer.BaseConfig());
        await c.Post("api/op/settings", new { lm, relayToken = "" });
        Assert.Equal(LmMode.Relay, c.Rt.Settings.Lm.Mode);
        Assert.True(c.Rt.Settings.Lm.CardSignin);
        Assert.Equal(card.Uid, c.Rt.Settings.Lm.HubCardUid);
        Assert.Equal("http://127.0.0.1:28080", c.Rt.Settings.Lm.HubPassUrl);
        Assert.False(c.Rt.Lm.RelayTokenSet);
        // back to token mode: the request still can't swap the card
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, hubAuth = "token", hubCardUid = "x" } });
        Assert.Equal(card.Uid, c.Rt.Settings.Lm.HubCardUid);
    }

    [Fact]
    public void Pages_offer_card_signin_and_skip_the_token_for_it()
    {
        var js = Www("app.js");
        Assert.DoesNotContain("s-cardsignin", Www("setup.html"));   // [2026-12-03] hubs and card sign-in are in Settings › LM only
        Assert.Contains("Sign in with my card (no relay token needed)", Www("settings.html"));
        Assert.Contains("id=\"mlhubpick\"", Www("settings.html"));
        Assert.Contains("!card.on() && !$(\"#relaytoken\")", js);
        Assert.Contains("...(card?.auth() || {})", js);
    }
}
