using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 16 (2026-11-19): two-column server browser: per-server players, Edit, Remove, Change tag secret.</summary>
public class ServerBrowserColumnsTests
{
    private sealed class FakeMatchmaker : HttpMessageHandler
    {
        public readonly List<string> Urls = new();
        public readonly List<bool> HadSecret = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Urls.Add(r.RequestUri!.ToString());
            HadSecret.Add(r.Headers.Contains("X-Tag-Secret"));
            var port = r.RequestUri!.Port;
            var body = port == 1
                ? """{"players":[{"name":"ALPHA","state":"inMatch","mode":"free","connection":"wired","quality":"stable","classId":3,"grade":2,"favMsId":1001,"badgeId":7,"clientVersion":"0.9.1","gameVersion":"IB-1.13-b106547","ip":"10.0.0.9","pilotId":42}]}"""
                : """{"players":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Players_column_reads_the_clicked_servers_own_list_filtered_and_without_a_secret()
    {
        await using var c = await TestClient.Start();
        var mm = new FakeMatchmaker();
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A", tagSecret = "fake-secret-a" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B" }))["id"]!.GetValue<string>();

        var ra = await c.Http.GetStringAsync($"api/op/servers/{a}/players");
        var j = JsonNode.Parse(ra)!;
        Assert.Equal(a, j["id"]!.GetValue<string>());
        Assert.Equal("online", j["state"]!.GetValue<string>());
        var p = j["players"]![0]!;
        Assert.Equal("ALPHA", p["name"]!.GetValue<string>());
        Assert.Equal("in_match", p["state"]!.GetValue<string>());
        Assert.Equal("wired", p["connection"]!.GetValue<string>());
        Assert.Equal(1001u, p["favMsId"]!.GetValue<uint>());
        Assert.DoesNotContain("10.0.0.9", ra);
        Assert.Equal(42u, p["pilotId"]!.GetValue<uint>());   // [2026-12-17 friend id] the Friend ID passes through; addresses still don't
        Assert.DoesNotContain("fake-secret", ra);
        Assert.NotNull(j["labels"]);
        Assert.Contains(mm.Urls, u => u.Contains("127.0.0.1:1/players"));
        Assert.DoesNotContain(true, mm.HadSecret);

        var rb = JsonNode.Parse(await c.Http.GetStringAsync($"api/op/servers/{b}/players"))!;
        Assert.Empty(rb["players"]!.AsArray());
        Assert.Contains(mm.Urls, u => u.Contains("127.0.0.1:2/players"));
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/op/servers/abcdef/players")).StatusCode);
    }

    [Fact]
    public async Task Players_column_is_operator_only()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A" }))["id"]!.GetValue<string>();
        var req = new HttpRequestMessage(HttpMethod.Get, $"api/op/servers/{a}/players"); req.Headers.Host = "evil.example";
        Assert.False((await c.Http.SendAsync(req)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Edit_changes_address_label_region_but_not_the_active_servers_address()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A" }))["id"]!.GetValue<string>();
        var b = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:2", label = "Server B" }))["id"]!.GetValue<string>();
        await c.Post($"api/op/servers/{a}/use", new { });

        await c.Post($"api/op/servers/{b}/edit", new { matchUrl = "127.0.0.1:5", label = "Server B West", region = "Europe" });
        var e = c.Rt.Servers.Get(b);
        Assert.Contains("127.0.0.1:5", e.MatchUrl);
        Assert.Equal(("Server B West", "Europe"), (e.Label, e.Region));

        Assert.Equal(HttpStatusCode.Conflict, (await c.PostRaw($"api/op/servers/{b}/edit", new { matchUrl = "127.0.0.1:1" })).StatusCode);   // duplicate
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostRaw($"api/op/servers/{a}/edit", new { matchUrl = "127.0.0.1:9" })).StatusCode);   // active
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw($"api/op/servers/{b}/edit", new { matchUrl = "ftp://x" })).StatusCode);
        await c.Post($"api/op/servers/{a}/edit", new { matchUrl = "", label = "Server A" });                                              // label only is fine
        Assert.Equal("Server A", c.Rt.Servers.Get(a).Label);
        Assert.Contains("127.0.0.1:1", c.Rt.Servers.Get(a).MatchUrl);
    }

    [Fact]
    public async Task Tag_secret_is_write_only_save_and_clear_status_is_Saved_or_Not_set()
    {
        await using var c = await TestClient.Start();
        var a = (await c.Post("api/op/servers/add", new { matchUrl = "127.0.0.1:1", label = "Server A" }))["id"]!.GetValue<string>();
        string Row(string json) => JsonNode.Parse(json)!["servers"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == a)!.ToJsonString();
        Assert.Contains("\"secretSaved\":false", Row(await c.Http.GetStringAsync("api/op/servers")));
        await c.Post($"api/op/servers/{a}/secret", new { tagSecret = "fake-change-secret" });
        var list = await c.Http.GetStringAsync("api/op/servers");
        Assert.Contains("\"secretSaved\":true", Row(list));
        Assert.DoesNotContain("fake-change-secret", list);
        await c.Post($"api/op/servers/{a}/secret/clear", new { });
        Assert.Contains("\"secretSaved\":false", Row(await c.Http.GetStringAsync("api/op/servers")));
    }

    [Fact]
    public async Task Servers_page_is_a_full_width_browser_with_hidden_add_form()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var html = await c.Http.GetStringAsync("players");
        Assert.DoesNotContain("class=\"srvcols\"", html);
        Assert.Contains("class=\"card srvlist srvbrowser\"", html);
        Assert.Contains("id=\"srvaddbtn\"", html);
        Assert.Contains("id=\"srvq\"", html);
        Assert.Contains("id=\"srvrefresh\"", html);
        Assert.Contains("id=\"srvupdated\"", html);
        Assert.Contains("id=\"srvfoot\"", html);
        Assert.Contains("data-tab=\"players\"", html);   // [2026-12-08] one page with Players
        Assert.Contains("data-srvtab=\"players\"", html);
        Assert.Contains("id=\"plserver\"", html);
        Assert.Contains("id=\"srvsum\"", html);
        Assert.Contains("<dialog id=\"adddlg\">", html);            // the add form only appears in a dialog
        Assert.DoesNotContain("<section class=\"card\"><h2>Add a server</h2>", html);
        Assert.Contains("<dialog id=\"editdlg\">", html);
        Assert.Contains("id=\"editkeyzone\"", html);
        Assert.Contains("id=\"editnewkey\"", html);
        Assert.Contains("<dialog id=\"newkeydlg\"", html);
        Assert.Contains("id=\"secclear\"", html);
        Assert.Matches("id=\"secval\" type=\"password\"", html);
        var css = await c.Http.GetStringAsync("app.css");
        Assert.DoesNotContain(".srvcols{", css);
        Assert.Contains(".srvtbl{", css);
        Assert.Contains(".dangerzone{", css);
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("\"Not set\"", js);
        Assert.DoesNotContain("Not saved", js);
        Assert.Contains("Private key", js);
        Assert.Contains("Clear the saved private key", js);              // Clear confirms
        Assert.Contains("remove.disabled = true", js);                  // no Remove on the active server
        Assert.DoesNotContain("Ask ${s.label} for a new key?", js);     // Get a new key uses the danger dialog, not window.confirm
        Assert.Contains("newkeydlg", js);
        Assert.Contains("exvs2MountPlayerCounts", js);
        Assert.Contains("/api/op/servers/summary", js);
        Assert.Contains("ondblclick", js);
        Assert.Contains("PLAYERS_TAB_ALIAS", js);                      // [2026-12-08] old /servers#... links open the same tab on Players
        var index = await c.Http.GetStringAsync("");
        Assert.Contains("id=\"playercounts-card\"", index);
        Assert.Contains("id=\"srvsum\"", index);
        Assert.Contains("href=\"/players\"", index);
        Assert.DoesNotContain("/servers#players", index);
    }
}
