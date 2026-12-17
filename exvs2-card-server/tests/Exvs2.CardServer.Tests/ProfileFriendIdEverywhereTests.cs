using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-17 friend id] A remote player's profile carries the Friend ID (pilot id) the matchmaker sends, so the
/// profile viewer shows it and offers Add friend wherever it is opened. An older matchmaker sends none: left out, as before.</summary>
public sealed class ProfileFriendIdEverywhereTests
{
    private const string SharedKey = "abcdefabcdefabcdefabcdefabcdef01";
    private const string KeyOnlyKey = "abcdefabcdefabcdefabcdefabcdef02";
    private const string PlainKey = "abcdefabcdefabcdefabcdefabcdef03";

    /// <summary>withPilot: a newer matchmaker that sends pilotId on list rows and beside the shared profile.</summary>
    private sealed class Mm(bool withPilot) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            var secret = r.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.Single() : null;
            HttpResponseMessage J(string s, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            string P(uint id) => withPilot ? $""","pilotId":{id}""" : "";
            if (path.EndsWith("/players"))
                return Task.FromResult(J($$$"""
                {"players":[{"name":"Remote","state":"idle","connection":"wired","quality":"stable","profileKey":"{{{SharedKey}}}"{{{P(555)}}}},
                {"name":"KeyOnly","state":"idle","connection":"wired","quality":"stable","profileKey":"{{{KeyOnlyKey}}}"{{{P(556)}}}},
                {"name":"Plain","state":"idle","connection":"wifi","quality":"stable","classId":2,"profileKey":"{{{PlainKey}}}"{{{P(557)}}}}]}
                """));
            if (secret is not null && path == "/tag/profile/" + SharedKey)
                return Task.FromResult(J(System.Text.Json.JsonSerializer.Serialize(new { ok = true, home = "self", profile = new { key = SharedKey, level = 12 } })[..^1] + P(555) + "}"));
            if (path.StartsWith("/tag/profile/")) return Task.FromResult(J("""{"ok":false}""", HttpStatusCode.NotFound));
            return Task.FromResult(J("""{"ok":true}"""));
        }
    }

    private static HttpClient Session(TestClient c)
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        h.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        return h;
    }

    private static async Task<JsonNode> GetJson(HttpClient h, string url)
    {
        var r = await h.GetAsync(url);
        var s = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode} {s}");
        return JsonNode.Parse(s)!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Remote_profiles_carry_the_friend_id_only_when_the_matchmaker_sends_it(bool withPilot)
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        c.Rt.Parity.Remote = new PlayerListClient(new Mm(withPilot));
        c.Rt.Parity.AnswerProbes = false;
        var card = FakeCard.Make(84);
        await ParityWebTests.CardIn(c, card);
        using var a = Session(c);
        Assert.True((await a.PostAsJsonAsync("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);

        // opened from the player list / leaderboards by key and name: the shared profile's own pilotId
        var shared = await GetJson(a, "api/profile?key=" + SharedKey + "&name=Remote");
        Assert.Equal("server", shared["source"]!.GetValue<string>());
        // opened by key only (a seat or leaderboard row with a key)
        var keyOnly = await GetJson(a, "api/profile?key=" + KeyOnlyKey + "&name=KeyOnly");   // a seat opened by key and name, no shared profile
        // a listed player without a shared profile: the list row's pilotId
        var plain = await GetJson(a, "api/profile?name=Plain");
        Assert.Equal("list", plain["source"]!.GetValue<string>());

        var players = await GetJson(a, "api/players");
        Assert.True(withPilot == false || players.ToJsonString().Contains("pilotId"), players.ToJsonString());
        if (withPilot)
        {
            Assert.Equal(555u, shared["pilotId"]!.GetValue<uint>());
            Assert.Equal(556u, keyOnly["pilotId"]!.GetValue<uint>());
            Assert.Equal(557u, plain["pilotId"]!.GetValue<uint>());
        }
        else
        {
            Assert.Null(shared["pilotId"]);
            Assert.Null(keyOnly["pilotId"]);
            Assert.Null(plain["pilotId"]);
        }
        foreach (var p in new[] { shared, keyOnly, plain })
        {
            Assert.Null(p["cardId"]);
            Assert.DoesNotContain("accessCode", p.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Player_list_rows_keep_a_valid_friend_id_and_drop_a_bad_one()
    {
        PlayerRow Row(string extra) => PlayerListClient.Clean((JsonObject)JsonNode.Parse(@"{""name"":""A"",""state"":""idle""" + extra + "}")!);
        Assert.Equal(4242u, Row(@",""pilotId"":4242").PilotId);
        Assert.Equal(0u, Row("").PilotId);
        Assert.Equal(0u, Row(@",""pilotId"":0").PilotId);
        Assert.Equal(0u, Row(@",""pilotId"":-3").PilotId);
        Assert.Equal(0u, Row(@",""pilotId"":""77""").PilotId);
        Assert.Equal(0u, Row(@",""pilotId"":5000000000").PilotId);
    }

    [Fact]
    public void Ui_passes_the_friend_id_on_player_list_room_and_leaderboard_names()
    {
        string Asset(string f) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot", f));
        Assert.Equal(2, Asset("parity.js").Split("\"data-ppilot\": p.name &&").Length - 1);
        Assert.Contains("\"data-ppilot\": p.name &&", Asset("rooms.js"));
        Assert.Equal(2, Asset("room.js").Split("\"data-ppilot\": !s.hidden &&").Length - 1);
        Assert.Equal(3, Asset("leaderboard.js").Split("\"data-ppilot\":").Length - 1);
        Assert.Equal(2, Asset("app.js").Split("\"data-ppilot\": !p.hidden && !p.cpu &&").Length - 1);
    }
}
