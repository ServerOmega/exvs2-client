using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10] "Show access code" on Cabs &gt; Cards in cabs: this PC only, from this web UI only, rate-limited, never logged.</summary>
public sealed class CardAccessCodeRevealTests
{
    const string Url = "api/op/cards/access-code";
    static async Task<string?> CsrfOf(HttpClient h)
    {
        var r = await h.GetAsync("cabs");
        if (!r.Headers.TryGetValues("Set-Cookie", out var sc)) return null;
        var c = sc.Select(s => s.Split(';')[0]).FirstOrDefault(s => s.StartsWith(WebSecurity.CsrfCookie + "=", StringComparison.Ordinal));
        return c?[(WebSecurity.CsrfCookie.Length + 1)..];
    }
    static Microsoft.AspNetCore.Http.DefaultHttpContext LocalCtx() { var h = new Microsoft.AspNetCore.Http.DefaultHttpContext(); h.Connection.RemoteIpAddress = IPAddress.Loopback; h.Request.Host = new Microsoft.AspNetCore.Http.HostString("127.0.0.1"); return h; }

    static async Task<(int Status, string Body, HttpResponseMessage Raw)> Post(HttpClient http, object body, bool uiHeader = true)
    {
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpResponseMessage r;
        if (uiHeader) r = await http.PostAsync(Url, content);
        else
        {
            // a client without the web UI's X-Requested-With header (the shared test client always sends it)
            using var bare = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = http.BaseAddress };
            r = await bare.PostAsync(Url, content);
        }
        return ((int)r.StatusCode, await r.Content.ReadAsStringAsync(), r);
    }

    static string LogText(TestClient c) => string.Join("\n", c.Rt.Log.Since(0, 100000).Select(l => l.Text));
    static string AuditText(TestClient c) => string.Join("\n", c.Rt.Server!.Context.Cards.AuditLog(null, 500).Select(a => a.Action + " " + a.Detail));

    static string? LanAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString();
        }
        catch { return null; }
    }

    [Fact]
    public async Task Shows_a_saved_card_and_a_cab_card_on_this_pc_and_never_logs_the_code()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/cards/add-random", new { name = "Show" });
        var saved = c.Rt.Games.Vault.All().Single();
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();

        var (st, body, raw) = await Post(c.Http, new { kind = "saved", id });
        Assert.Equal(200, st);
        Assert.Equal(CardIdentity.Norm(saved.Card.AccessCode), JsonNode.Parse(body)!["accessCode"]!.GetValue<string>());
        Assert.Contains("no-store", raw.Headers.CacheControl?.ToString() ?? "");
        Assert.DoesNotContain(saved.Card.ChipId, body, StringComparison.OrdinalIgnoreCase);

        // the audit trail names the card by its masked tail only
        var audit = c.Rt.Server!.Context.Cards.AuditLog(null, 500).Where(a => a.Action == "card.access_code_shown").ToList();
        Assert.Single(audit);
        Assert.Contains(saved.Card.Masked, audit[0].Detail);
        foreach (var code in new[] { saved.Card.AccessCode, saved.Card.ChipId })
        {
            Assert.DoesNotContain(code, LogText(c), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(code, AuditText(c), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_request_that_did_not_come_from_this_web_ui_is_refused()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/cards/add-random", new { name = "Show" });
        var saved = c.Rt.Games.Vault.All().Single();
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var (st, body, _) = await Post(c.Http, new { kind = "saved", id }, uiHeader: false);
        Assert.Equal(403, st);
        Assert.DoesNotContain(saved.Card.AccessCode, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_cards_get_a_plain_one_line_error()
    {
        await using var c = await TestClient.Start();
        var (st, body, _) = await Post(c.Http, new { kind = "saved", id = "nope" });
        Assert.Equal(404, st);
        Assert.Equal("That card isn't in Your cards.", JsonNode.Parse(body)!["message"]!.GetValue<string>());
        var (st2, _, _) = await Post(c.Http, new { kind = "other", id = "x" });
        Assert.Equal(400, st2);
    }

    [Fact]
    public async Task Too_many_requests_are_slowed_down_like_access_code_sign_in()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/cards/add-random", new { name = "Show" });
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        for (var i = 0; i < WebSecurity.FreeTries + 1; i++) Assert.Equal(200, (await Post(c.Http, new { kind = "saved", id })).Status);
        var (st, body, raw) = await Post(c.Http, new { kind = "saved", id });
        Assert.Equal(429, st);
        Assert.True(raw.Headers.RetryAfter is not null);
        Assert.Contains("Wait", body);
    }

    [Fact]
    public async Task Another_device_on_the_network_is_refused_even_as_operator()
    {
        var lan = LanAddress();
        Assert.False(lan is null, "no network address on this machine, so the LAN refusal couldn't be tested");
        await using var c = await TestClient.Start(dir =>
        {
            var cfgPath = Path.Combine(dir, Exvs2.CardServer.Core.Config.ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(cfgPath))!;
            var game = cfg["listen"]!["game"]!.GetValue<string>();
            var port = game[(game.LastIndexOf(':') + 1)..];
            cfg["listen"]!["game"] = "http://0.0.0.0:" + port;
            File.WriteAllText(cfgPath, cfg.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "data", "client.json"), "{\"lm\":{\"mode\":\"off\"},\"lanWebAccess\":true}");
            File.WriteAllText(Path.Combine(dir, "data", "operator-password.json"), "{}");
        });
        await c.Post("api/op/cards/add-random", new { name = "Show" });
        var saved = c.Rt.Games.Vault.All().Single();
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var port2 = new Uri(c.Rt.WebUrl).Port;

        using var remote = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri($"http://{lan}:{port2}/") };
        remote.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        HttpResponseMessage probe;
        try { probe = await remote.GetAsync("cabs"); }
        catch (HttpRequestException ex) { Assert.Fail("the LAN listener isn't reachable here: " + ex.Message); return; }
        Assert.True(probe.IsSuccessStatusCode, "LAN page: " + (int)probe.StatusCode);

        // not signed in
        var (st, body, _) = await Post(remote, new { kind = "saved", id });
        Assert.Equal(403, st);
        Assert.Contains(ClientCardReveal.LocalOnlyMessage, body);
        Assert.DoesNotContain(saved.Card.AccessCode, body, StringComparison.OrdinalIgnoreCase);

        // signed in as operator from the other device: still refused
        c.Rt.Security.ChangePassword(LocalCtx(), null, "operator-pass-123");
        // get an operator session from this PC, then send that session cookie from the other device
        var login = await c.PostRaw("api/op/login", new { password = "operator-pass-123" });
        Assert.True(login.IsSuccessStatusCode, "operator login on this PC: " + (int)login.StatusCode);
        var op = login.Headers.TryGetValues("Set-Cookie", out var setc) ? setc.Select(s => s.Split(';')[0]).FirstOrDefault(s => s.StartsWith(WebSecurity.OpCookie + "=", StringComparison.Ordinal)) : null;
        Assert.NotNull(op);
        remote.DefaultRequestHeaders.Remove("Cookie"); remote.DefaultRequestHeaders.Add("Cookie", op);
        var vault = await remote.GetAsync("api/op/vault");
        Assert.True(vault.IsSuccessStatusCode, "operator vault from LAN: " + (int)vault.StatusCode);
        var (st2, body2, _) = await Post(remote, new { kind = "saved", id });
        Assert.Equal(403, st2);
        Assert.Contains(ClientCardReveal.LocalOnlyMessage, body2);
        Assert.DoesNotContain(saved.Card.AccessCode, body2, StringComparison.OrdinalIgnoreCase);

        // this PC still works
        Assert.Equal(200, (await Post(c.Http, new { kind = "saved", id })).Status);
        Assert.DoesNotContain(saved.Card.AccessCode, LogText(c), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Shows_the_card_a_cab_uses()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "ShowCab");
        var folderCard = CardIdentity.Generate();
        folderCard.WriteFolder(dir);
        var added = c.Rt.Games.Add(dir, "ShowCab");
        var client = c.Rt.Games.CabCards.Identity(added.Id)!;

        var (st, body, _) = await Post(c.Http, new { kind = "cab", id = added.Id });
        Assert.Equal(200, st);
        var got = JsonNode.Parse(body)!["accessCode"]!.GetValue<string>();
        var expected = c.Rt.Games.State(added.Id).UseClientCard ? client.AccessCode : folderCard.AccessCode;
        Assert.Equal(CardIdentity.Norm(expected), got);

        Assert.DoesNotContain(client.AccessCode, LogText(c), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(folderCard.AccessCode, LogText(c), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_pin_on_the_card_does_not_block_the_reveal_on_this_pc()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/cards/add-random", new { name = "Pinned" });
        var saved = c.Rt.Games.Vault.All().Single();
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var rec = c.Rt.Server!.Context.Cards.FindByUid(CardVault.UidOf(saved.Card));
        Assert.NotNull(rec);
        c.Rt.Security.Pins.Change(rec!.CardId, null, "4321");
        Assert.True(c.Rt.Security.Pins.Has(rec.CardId));
        var (st, body, _) = await Post(c.Http, new { kind = "saved", id });
        Assert.Equal(200, st);
        Assert.Equal(CardIdentity.Norm(saved.Card.AccessCode), JsonNode.Parse(body)!["accessCode"]!.GetValue<string>());
    }
}
