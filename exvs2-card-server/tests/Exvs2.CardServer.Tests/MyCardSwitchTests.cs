using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Change card / Sign out on My card, Friends empty-panel fix, and suit names on Stats.</summary>
public class MyCardSwitchTests
{
    private static async Task<(TestClient C, LegacyFixture F, FakeCard A)> WithCard()
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        var a = FakeCard.Make(4101);
        f.AddCard(a, "PILOT4101", 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        return (c, f, a);
    }

    private static string? CookieValue(CookieContainer cookies, Uri uri, string name) =>
        cookies.GetCookies(uri).Cast<Cookie>().FirstOrDefault(x => x.Name == name)?.Value;

    private static HttpClient ClientFor(TestClient c, CookieContainer cookies)
    {
        var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        http.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        return http;
    }

    private static async Task<HttpResponseMessage> Post(HttpClient http, string url, object body) =>
        await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    [Fact]
    public async Task Sign_out_invalidates_the_owner_session_even_if_the_old_cookie_is_resent()
    {
        var (c, f, a) = await WithCard();
        await using var _c = c; using var _f = f;
        var cookies = new CookieContainer();
        using var http = ClientFor(c, cookies);
        var login = await Post(http, "api/card/login", new { accessCode = a.AccessCode });
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("api/card/me")).StatusCode);
        var token = CookieValue(cookies, http.BaseAddress!, WebSecurity.OwnerCookie);
        Assert.False(string.IsNullOrEmpty(token));

        var logout = await Post(http, "api/card/logout", new { });
        Assert.True(logout.IsSuccessStatusCode, await logout.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/card/me")).StatusCode);

        // Resend the captured cookie on a fresh client: the server must have dropped the session, not only cleared the browser cookie.
        var stale = new CookieContainer();
        stale.Add(http.BaseAddress!, new Cookie(WebSecurity.OwnerCookie, token!));
        using var replay = ClientFor(c, stale);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replay.GetAsync("api/card/me")).StatusCode);

        // Signing out of the card must not break operator access on this PC.
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/op/settings")).StatusCode);
    }

    [Fact]
    public async Task Choices_list_masks_ids_and_never_returns_access_codes_or_chip_ids()
    {
        var (c, f, a) = await WithCard();
        await using var _c = c; using var _f = f;
        var game = Path.Combine(c.Dir, "EXVS2IB_V29");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        File.WriteAllText(Path.Combine(game, "card.ini"), $"[card]\r\naccessCode={a.AccessCode}\r\nchipId={a.ChipId}\r\n");
        c.Rt.Games.Add(game, "V29");

        var swap = new CardSwapper(c.Data, () => c.Rt.Games.List(), new CabRunningCheck());
        var saved = swap.AddCurrent(c.Rt.Games.List().Single().Id, "Cab 1 card");

        var json = await (await c.Http.GetAsync("api/card/choices")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(a.AccessCode, json);
        Assert.DoesNotContain(a.ChipId, json);
        Assert.DoesNotContain("accessCode", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chipId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(saved.Id, json);
        var node = JsonNode.Parse(json)!;
        var masked = node["cabs"]!.AsArray().Concat(node["saved"]!.AsArray()).Select(x => x!["masked"]!.GetValue<string>()).ToList();
        Assert.All(masked, m => Assert.StartsWith(CardIdentity.Mask("12345678")[..4], m)); // "••••"
        Assert.Equal("V29", node["cabs"]![0]!["folderName"]!.GetValue<string>());
        Assert.Contains(node["saved"]!.AsArray(), x => x!["label"]!.GetValue<string>() == "Cab 1 card");
        // the cab uses its Client card (the default since 2026-11-30); the saved copy of that card has the cab row's name,
        // so the page (merging by card and name) shows it once
        var cab = node["cabs"]![0]!;
        var same = node["saved"]!.AsArray().Where(x => x!["masked"]!.GetValue<string>() == cab["masked"]!.GetValue<string>()).ToList();
        Assert.NotEmpty(same);
        Assert.All(same, x => Assert.Equal(cab["name"]?.ToString(), x!["name"]?.ToString()));

        // Picking a saved card by id must not sign anyone in.
        var sneak = await c.PostRaw("api/card/login", new { id = saved.Id, savedId = saved.Id });
        Assert.False(sneak.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/me")).StatusCode);
    }

    [Fact]
    public async Task Operator_still_cannot_open_another_card_without_its_access_code()
    {
        var (c, f, a) = await WithCard();
        await using var _c = c; using var _f = f;
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/card/friends")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/card/editor")).StatusCode);
        await c.Post("api/card/login", new { accessCode = a.AccessCode });
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/card/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/card/friends")).StatusCode);
        await c.Post("api/card/logout", new { });
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.GetAsync("api/card/friends")).StatusCode);
    }

    [Fact]
    public void My_card_header_has_change_card_and_sign_out_and_the_new_layout()
    {
        var html = Encoding.UTF8.GetString(ClientWeb.Asset("card.html")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.css")!);
        Assert.Contains("id=\"cardchange\"", html);
        Assert.Contains("id=\"cardout\"", html);
        Assert.Contains("class=\"mine-actions\"", html);
        var name = html.IndexOf("id=\"pname\"", StringComparison.Ordinal);
        var change = html.IndexOf("id=\"cardchange\"", StringComparison.Ordinal);
        var signOut = html.IndexOf("id=\"cardout\"", StringComparison.Ordinal);
        var editor = html.IndexOf("id=\"editor\"", StringComparison.Ordinal);
        Assert.True(name > 0 && change > name && signOut > change && editor > signOut);
        Assert.DoesNotContain("id=\"cardout\"", html[(editor + 1)..]);
        // [2026-11-22] Profile, Friends and Teams and Recent results are gone; Player settings is the focus
        Assert.DoesNotContain("id=\"profile-card\"", html);
        Assert.DoesNotContain("id=\"results\"", html);
        Assert.Contains("id=\"triad-host\"", html);
        Assert.Contains("side-account", js);
        Assert.Contains("RECENT_CARDS", js);
        Assert.Contains("accessCode", js); // typed login still exists
        Assert.DoesNotContain("localStorage.setItem(RECENT_CARDS, JSON.stringify(cur.slice(0, 8).concat", js);
        Assert.Contains("if (!entry || entry.accessCode || entry.chipId) return", js);
        Assert.Contains("mine-head-row", css);
        Assert.Contains(".oe .oe-commit{display:grid;grid-template-columns:1fr 1fr", css);
    }

    [Fact]
    public void Friends_page_shows_a_sign_in_panel_when_signed_out_and_helpers_load_off_my_card()
    {
        var social = Encoding.UTF8.GetString(ClientWeb.Asset("social.js")!);
        var edit = Encoding.UTF8.GetString(ClientWeb.Asset("cardedit.js")!);
        var friends = Encoding.UTF8.GetString(ClientWeb.Asset("friends.html")!);
        Assert.Contains("Sign in on My card", social);
        Assert.Contains("friends-signin", social);
        Assert.Contains("id=\"friends-root\"", friends);
        Assert.DoesNotContain("if (document.body?.dataset.page !== \"card\") return;", edit);
        Assert.Contains("window.exvs2Oe =", edit);
        var oe = edit.IndexOf("window.exvs2Oe =", StringComparison.Ordinal);
        var ret = edit.IndexOf("if (host) document.addEventListener", StringComparison.Ordinal);
        Assert.True(oe > 0 && ret > oe);
    }

    [Fact]
    public void Stats_history_and_replays_resolve_suit_names()
    {
        var stats = Encoding.UTF8.GetString(ClientWeb.Asset("stats.js")!);
        var play = Encoding.UTF8.GetString(ClientWeb.Asset("cardplay.js")!);
        var hist = Encoding.UTF8.GetString(ClientWeb.Asset("history.js")!);
        var app = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("exvs2LoadSuitNames", stats);
        Assert.Contains("exvs2SuitDisplay", stats);
        Assert.Contains("function suitDisplay", app);
        Assert.Contains("window.exvs2LoadSuitNames", hist);
        Assert.Contains("msName(", play);
        Assert.Contains("exvs2SuitDisplay", Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!));
    }
}
