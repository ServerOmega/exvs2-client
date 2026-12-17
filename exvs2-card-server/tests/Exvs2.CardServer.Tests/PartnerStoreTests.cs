using System.Net;
using Exvs2.CardServer.Local.Lm;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-16 partner store] Play together across homes: the matchmaker's answer and the LM settings while paired.</summary>
public class PartnerStoreTests
{
    const string Store = "00112233445566778899aabbccddeeff";
    const string Grant = "v=1\nrelay=192.0.2.10:28093\nsession=0123456789abcdef\nslot=0\nkey=000102030405060708090a0b0c0d0e0f\nexpires=4000000000\nfirst=1\npeer=1,352478274,198.18.2.21:48002\n";

    static string Paired(string? store = Store, string? lm = null, string grant = Grant) => System.Text.Json.JsonSerializer.Serialize(new
    {
        ok = true, state = "paired", store, lm = lm ?? "pair-" + store, seat = 1, cabId = 0x15026441u, roomId = 0xFE000001u,
        partner = new { pilotId = 20u, seat = 2, cabId = 0x15026442u }, hub = new { host = "hub.example", port = 28100, keyPin = (string?)null },
        grant, expires = 4000000000L,
    });

    [Fact]
    public void CabId_IsWhatTheGameBuilds()
    {
        Assert.Equal(0x15026443u, PartnerStore.CabId(IPAddress.Parse("192.168.1.21"), 3));
        Assert.Equal(0u, PartnerStore.CabId(IPAddress.Parse("2001:db8::1"), 3));
        Assert.Equal(0u, PartnerStore.CabId(IPAddress.Parse("192.168.1.21"), 0));
    }

    [Fact]
    public void Parse_Paired()
    {
        var a = PartnerStore.Parse(200, Paired());
        Assert.True(a.Paired);
        Assert.Equal("pair-" + Store, a.Lm);
        Assert.Equal((1, 2, 20u), (a.Seat, a.PartnerSeat, a.PartnerPilotId));
        Assert.Equal(0xFE000001u, a.RoomId);
        Assert.Equal(Grant, a.Grant);
        Assert.Equal("hub.example", a.HubHost);
    }

    [Fact]
    public void Parse_WaitingAndErrors_ArePlainLines()
    {
        var w = PartnerStore.Parse(200, """{"ok":true,"state":"waiting","retryMs":1000}""");
        Assert.True(w.Waiting);
        Assert.Equal(1000, w.RetryMs);
        Assert.Equal("Pick a partner other than yourself.", PartnerStore.Parse(400, """{"ok":false,"error":"Pick a partner other than yourself."}""").Error);
        Assert.Contains("can't connect players across homes yet", PartnerStore.Parse(404, "").Error);
        Assert.Contains("didn't answer", PartnerStore.Parse(0, null).Error);
    }

    [Theory]
    [InlineData("not-a-store", null)]
    [InlineData(Store, "main")]          // an answer that points the relay at another LM is refused
    public void Parse_DamagedAnswers_AreRefused(string store, string? lm)
    {
        var a = PartnerStore.Parse(200, Paired(store, lm));
        Assert.Equal("error", a.State);
    }

    [Fact]
    public void Parse_BadGrant_IsRefused() => Assert.Equal("error", PartnerStore.Parse(200, Paired(grant: "relay=x\n")).State);

    [Fact]
    public void PairSettings_RelayOnTheStore_WithCardSignin_RestKept()
    {
        var mine = new LmSettings { Mode = LmMode.Local, HubHost = "own.example", HubPort = 48100, HubAuth = "token", Lm = "main", LmCode = "secret-code", Seats = 16, HubPassUrl = "https://mm.example", HubCardUid = "card1" };
        var a = PartnerStore.Parse(200, Paired());
        var s = PartnerStore.PairSettings(mine, a);
        Assert.Equal(LmMode.Relay, s.Mode);
        Assert.True(s.CardSignin);
        Assert.Equal("pair-" + Store, s.Lm);
        Assert.Null(s.LmCode);
        Assert.Equal(("hub.example", 28100), (s.HubHost, s.HubPort));
        Assert.True(s.BootSettings!.PeerSync);
        Assert.Equal(16, s.Seats);
        // the saved settings are untouched (Stop puts them back)
        Assert.Equal((LmMode.Local, "main", "secret-code", "token"), (mine.Mode, mine.Lm, mine.LmCode, mine.HubAuth));
        Assert.Null(mine.BootSettings);
    }

    [Fact]
    public void Problem_SaysWhatToDoFirst()
    {
        Assert.Contains("Card sign-in", PartnerStore.Problem(new LmSettings())!);
        Assert.Contains("built-in LM", PartnerStore.Problem(new LmSettings { Mode = LmMode.Official })!);
        Assert.Null(PartnerStore.Problem(new LmSettings { HubPassUrl = "https://mm.example", HubCardUid = "card1" }));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("sub.localhost")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("169.254.169.254")]
    [InlineData("hub.example/evil")]
    public void Parse_UnsafeHubHost_IsRefused(string badHost)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            ok = true, state = "paired", store = Store, lm = "pair-" + Store, seat = 1, cabId = 0x15026441u, roomId = 0xFE000001u,
            partner = new { pilotId = 20u, seat = 2, cabId = 0x15026442u }, hub = new { host = badHost, port = 28100, keyPin = (string?)null },
            grant = Grant, expires = 4000000000L,
        });
        var a = PartnerStore.Parse(200, json);
        Assert.Equal("error", a.State);
    }

    [Fact]
    public void HubProblem_RefusesUnrecognizedHostAndConflictingPin_AllowsConfiguredOrMatchmakerHost()
    {
        var saved = new LmSettings { HubHost = "hub.example", HubKey = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", HubPassUrl = "https://mm.example" };
        var same = new PartnerAnswer("paired", HubHost: "hub.example", HubPort: 28100, HubKeyPin: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Assert.Null(PartnerStore.HubProblem(saved, same, "https://mm.example:28443"));

        var mmHost = new PartnerAnswer("paired", HubHost: "mm.example", HubPort: 28100);
        Assert.Null(PartnerStore.HubProblem(saved, mmHost, "https://mm.example:28443"));

        var rogue = new PartnerAnswer("paired", HubHost: "evil.attacker.example", HubPort: 28100);
        Assert.Contains("unrecognized", PartnerStore.HubProblem(saved, rogue, "https://mm.example:28443")!, StringComparison.OrdinalIgnoreCase);

        var badPin = new PartnerAnswer("paired", HubHost: "hub.example", HubPort: 28100, HubKeyPin: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        Assert.Contains("different LM hub key", PartnerStore.HubProblem(saved, badPin, "https://mm.example:28443")!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Partner_routes_reject_non_local_card_owner_and_allow_local_operator_owner()
    {
        await using var c = await TestClient.Start();
        var card = FakeCard.Make(61);
        var keys = Exvs2.CardServer.Core.Security.CardKeys.Derive(card.AccessCode, card.ChipId);
        var (rec, _) = c.Rt.Server!.Context.Cards.Create(keys, c.Rt.Config.Config, playerName: "PILOT");
        c.Rt.Server.Context.Cards.NoteAccessCode(rec.CardId, card.AccessCode);
        var login = await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId });
        Assert.True(login.IsSuccessStatusCode);

        // Local signed-in card owner on this PC can read status and stop
        var localGet = await c.Http.GetAsync("api/card/partner");
        var csrf = localGet.Headers.TryGetValues("Set-Cookie", out var sc) ? sc.Select(x => x.Split(';')[0]).FirstOrDefault(x => x.StartsWith(Exvs2.CardServer.Web.WebSecurity.CsrfCookie + "=", StringComparison.Ordinal))?.Split('=')[1] : null;
        Assert.Equal(System.Net.HttpStatusCode.OK, localGet.StatusCode);
        var localStop = await c.PostRaw("api/card/partner/stop", new { });
        Assert.Equal(System.Net.HttpStatusCode.OK, localStop.StatusCode);

        // A non-loopback Host header (LAN / re-pointed domain) is rejected with 403 local_only even with the owner cookie
        var port = new Uri(c.Rt.WebUrl).Port;
        async Task<System.Net.HttpStatusCode> AsNonLocal(HttpMethod method, string path)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Host = $"other.lan:{port}";
            req.Headers.Add("X-Requested-With", "exvs2");
            if (!string.IsNullOrEmpty(csrf)) req.Headers.Add(Exvs2.CardServer.Web.WebSecurity.CsrfHeader, csrf);
            if (method == HttpMethod.Post)
                req.Content = new StringContent("{\"partner\":0}", System.Text.Encoding.UTF8, "application/json");
            using var resp = await c.Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("local_only", body);
            return resp.StatusCode;
        }

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, await AsNonLocal(HttpMethod.Get, "api/card/partner"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, await AsNonLocal(HttpMethod.Post, "api/card/partner/start"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, await AsNonLocal(HttpMethod.Post, "api/card/partner/stop"));
        _ = card;
    }
}
