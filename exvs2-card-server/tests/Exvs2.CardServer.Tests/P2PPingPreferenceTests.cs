using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Web;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class P2PPingPreferenceTests
{
    [Fact]
    public async Task Lag_avoidance_is_per_card_persisted_capability_limited_and_restated_with_presence()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var disposable = c;
        var reply = JsonNode.Parse(Supported)!;
        reply["p2pPing"]!["avoidLag"] = JsonNode.Parse("""
            {"enabled":true,"choices":["off","on","always"],"thresholdMs":290,"metric":"p50","holdSeconds":30,"cooldownMinutes":60}
            """);
        mm.PresenceReply = reply.ToJsonString();
        var card = FakeCard.Make(893);
        var pilot = await ParityWebTests.CardIn(c, card);
        var id = c.Rt.Server!.Context.Cards.FindByPilot(pilot)!.CardId;
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.Equal("on", c.Rt.Parity.Filters.Prefs(id).AvoidLagPairs);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,
            (await c.PostRaw("api/card/connfilter", new { avoidLagPairs = "off" })).StatusCode);
        await c.Post("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId });
        foreach (var choice in new[] { "off", "always", "on" })
        {
            await c.Post("api/card/connfilter", new { avoidLagPairs = choice });
            Assert.Equal(choice, new ConnFilterStore(c.Rt.Config.DataDir).Prefs(id).AvoidLagPairs);
            Assert.Equal("on", c.Rt.Parity.Filters.Prefs(9999).AvoidLagPairs);
            await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
            var report = JsonNode.Parse(mm.Snapshot().Last(x => x.Path == "/tag/presence").Body)!;
            Assert.Equal(choice, report["avoidLagPairs"]!.GetValue<string>());
        }
        Assert.Equal(System.Net.HttpStatusCode.BadRequest,
            (await c.PostRaw("api/card/connfilter", new { avoidLagPairs = "never" })).StatusCode);
        await c.Post("api/card/connfilter", new { avoidLagPairs = "always" });
        reply["p2pPing"]!["avoidLag"]!["choices"] = new JsonArray("off", "on");
        mm.PresenceReply = reply.ToJsonString();
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        await c.Post("api/card/connfilter", new { minBars = 3 }); // preserve an existing Always across server policy changes
        Assert.Equal("always", (await c.Get("api/card/connfilter"))["avoidLagPairs"]!.GetValue<string>());
        await c.Post("api/card/connfilter", new { avoidLagPairs = "off" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest,
            (await c.PostRaw("api/card/connfilter", new { avoidLagPairs = "always" })).StatusCode);
        reply["p2pPing"]!.AsObject().Remove("avoidLag");
        mm.PresenceReply = reply.ToJsonString();
        await c.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        Assert.Null((await c.Get("api/card/connfilter"))["p2pPing"]!["avoidLag"]);
    }

    [Theory]
    [InlineData("choices", "[\"off\",\"always\"]")]
    [InlineData("choices", "[\"off\",\"on\",\"on\"]")]
    [InlineData("metric", "\"average\"")]
    [InlineData("thresholdMs", "0")]
    public void Invalid_optional_avoidance_does_not_disable_the_existing_P2P_capability(string field, string value)
    {
        var reply = JsonNode.Parse(Supported)!;
        var avoid = JsonNode.Parse("""{"enabled":true,"choices":["off","on"],"thresholdMs":290,"metric":"p50","holdSeconds":30,"cooldownMinutes":60}""")!;
        avoid[field] = JsonNode.Parse(value);
        reply["p2pPing"]!["avoidLag"] = avoid;
        var cap = PlayerListClient.ParseConn(reply.AsObject())!.P2PPing;
        Assert.NotNull(cap);
        Assert.Null(cap!.AvoidLag);
    }

    private const string Supported = """
        {"ok":true,"connFilter":{"enabled":false},"p2pPing":{"v":1,"enabled":true,"peerRtt":true,
        "choicesMs":[80,120,160,200],"widenSteps":[30,45,60],"minSamples":10,"maxAgeSeconds":600}}
        """;

    [Fact]
    public async Task Every_active_card_sends_the_client_limit_then_explicit_Any_and_capabilities_are_source_bound()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var disposable = c;
        var first = await CurrentRoomTests.MakeCard(c, 581, "FIRST");
        var second = await CurrentRoomTests.MakeCard(c, 582, "SECOND");
        c.Rt.Parity.Here.Seen(first.Id);
        c.Rt.Parity.Here.Seen(second.Id);
        // [2026-12-20] the sent limit follows each card's own minimum bars: 4+ = 160 ms, Any = 0
        c.Rt.Settings.MaxP2PPingMs = 120;   // the old Client-wide setting is no longer sent
        c.Rt.Parity.Filters.Set(first.Id, new ConnPrefs("anyone", 4, false));
        mm.PresenceReply = Supported;
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var reports = mm.Snapshot().Where(r => r.Path == "/tag/presence").ToArray();
        Assert.Equal(2, reports.Length);
        Assert.Equal(new[] { 0, 160 }, reports.Select(r => JsonNode.Parse(r.Body)!["maxP2pPingMs"]!.GetValue<int>()).OrderBy(x => x).ToArray());
        Assert.Equal(80, P2PPingCapability.FromMinBars(5));
        Assert.Equal(200, P2PPingCapability.FromMinBars(3));
        Assert.Equal(0, P2PPingCapability.FromMinBars(0));
        var source = c.Rt.Parity.PresenceTarget(first.Id)!.Value.Url;
        Assert.True(c.Rt.Parity.P2PCapabilityFor(first.Id, source)!.Enabled);
        Assert.Null(c.Rt.Parity.P2PCapabilityFor(first.Id, "https://other.invalid"));
        Assert.False(c.Rt.Parity.ConnStatus[first.Id].Enabled); // top-level capability survives disabled bars filter
        c.Rt.Parity.Filters.Set(first.Id, new ConnPrefs("anyone", 0, false));
        mm.PresenceReply = "{\"ok\":true}";
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Equal(4, mm.Snapshot().Count(r => r.Path == "/tag/presence"));
        Assert.All(mm.Snapshot().Where(r => r.Path == "/tag/presence").Skip(2),
            r => Assert.Equal(0, JsonNode.Parse(r.Body)!["maxP2pPingMs"]!.GetValue<int>()));
        Assert.Null(c.Rt.Parity.P2PCapabilityFor(first.Id, source));
    }

    [Theory]
    [InlineData("v", "2")]
    [InlineData("peerRtt", "\"true\"")]
    [InlineData("minSamples", "0")]
    [InlineData("maxAgeSeconds", "-1")]
    [InlineData("choicesMs", "[100]")]
    [InlineData("widenSteps", "[60,30]")]
    public void Malformed_or_unknown_capabilities_are_not_support(string field, string value)
    {
        var reply = JsonNode.Parse(Supported)!.AsObject();
        reply["p2pPing"]![field] = JsonNode.Parse(value);
        Assert.Null(PlayerListClient.ParseConn(reply)!.P2PPing);
        Assert.Null(PlayerListClient.ParseConn(new JsonObject())!.P2PPing);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(120)]
    [InlineData(160)]
    [InlineData(200)]
    public async Task Limit_is_client_wide_persisted_and_does_not_change_card_preferences(int limit)
    {
        await using var c = await TestClient.Start();
        Assert.Equal(0, c.Rt.Settings.MaxP2PPingMs);
        var cardPreferences = new ConnPrefs("anyone", 4, true);
        c.Rt.Parity.Filters.Set(999, cardPreferences);
        var result = await c.Post("api/op/match-prefs/p2p", new { maxP2PPingMs = limit });
        Assert.Equal(limit, result["maxP2PPingMs"]!.GetValue<int>());
        Assert.Equal(limit, ClientSettings.Load(c.Rt.Config.DataDir).MaxP2PPingMs);
        Assert.Equal(cardPreferences, c.Rt.Parity.Filters.Prefs(999));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100)]
    [InlineData(201)]
    public async Task Unsupported_limit_is_rejected_without_changing_the_setting(int limit)
    {
        await using var c = await TestClient.Start();
        var result = await c.PostRaw("api/op/match-prefs/p2p", new { maxP2PPingMs = limit });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(0, c.Rt.Settings.MaxP2PPingMs);
    }

    [Fact]
    public async Task Client_preference_still_requires_the_existing_same_origin_write_protection()
    {
        await using var c = await TestClient.Start();
        using var remote = new HttpClient { BaseAddress = c.Http.BaseAddress };
        using var response = await remote.PostAsync("api/op/match-prefs/p2p",
            new StringContent("{\"maxP2PPingMs\":80}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, c.Rt.Settings.MaxP2PPingMs);
    }
}
