using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-10 team-up status] The presence reply words about a card waiting for its tag-team partner (<c>teamUp</c>) and about a cab
/// that must update (<c>updateNeeded</c>): parsing, the Client's own poll (GET /api/op/teamup), the faster heartbeat while waiting,
/// and the one-line texts in every language.
/// </summary>
public class TeamUpStatusTests
{
    static ConnReply? Parse(string json) => PlayerListClient.ParseConn(JsonNode.Parse(json)!.AsObject());

    [Theory]
    [InlineData("{\"teamUp\":{\"state\":\"partner_not_searching\"}}", "partner_not_searching")]
    [InlineData("{\"teamUp\":{\"state\":\"partner_in_team_up\"}}", "partner_in_team_up")]
    [InlineData("{\"teamUp\":{\"state\":\"partner_other_mode\"}}", "partner_other_mode")]
    [InlineData("{\"teamUp\":{\"state\":\"paired\"}}", "paired")]
    [InlineData("{\"teamUp\":{\"state\":\"Partner-In-Team-Up\"}}", "partner_in_team_up")]
    [InlineData("{\"teamUp\":\"paired\"}", "paired")]
    public void A_known_team_up_state_is_read_with_or_without_connection_filters(string json, string expect)
    {
        Assert.Equal(expect, Parse(json)!.TeamUp);
        // the same words next to an enabled filter block
        var withFilter = json[..^1] + ",\"connFilter\":{\"enabled\":true}}";
        Assert.Equal(expect, Parse(withFilter)!.TeamUp);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"teamUp\":null}")]
    [InlineData("{\"teamUp\":{\"state\":\"something_new\"}}")]
    [InlineData("{\"teamUp\":{\"state\":5}}")]
    [InlineData("{\"teamUp\":[1,2]}")]
    public void Anything_else_shows_nothing(string json)
    {
        Assert.Null(Parse(json)!.TeamUp);
    }

    [Fact]
    public void The_update_reason_is_the_named_constant_and_any_other_ask_is_a_plain_update()
    {
        Assert.Equal(TeamUpWire.ReasonRelayUnsupported, Parse("{\"updateNeeded\":{\"reason\":\"relay_unsupported\"}}")!.UpdateNeeded);
        Assert.Equal("update", Parse("{\"updateNeeded\":{\"reason\":\"other\"}}")!.UpdateNeeded);
        Assert.Equal("update", Parse("{\"updateNeeded\":{}}")!.UpdateNeeded);
        Assert.Equal("update", Parse("{\"updateNeeded\":true}")!.UpdateNeeded);
        Assert.Null(Parse("{\"updateNeeded\":false}")!.UpdateNeeded);
        Assert.Null(Parse("{}")!.UpdateNeeded);
        Assert.Null(Parse("{\"updateNeeded\":\"yes\"}")!.UpdateNeeded);
    }

    [Fact]
    public void The_most_useful_state_comes_first()
    {
        var order = new[] { "paired", "partner_not_searching", "partner_other_mode", "partner_in_team_up" }.OrderBy(TeamUpWire.Rank).ToArray();
        Assert.Equal(new[] { "partner_in_team_up", "partner_other_mode", "partner_not_searching", "paired" }, order);
    }

    [Fact]
    public async Task The_Client_poll_lists_the_waiting_cards_and_the_update_ask_and_drops_a_card_that_left()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 601, "AMURO");
        var b = await CurrentRoomTests.MakeCard(c, 602, "SAYLA");
        var empty = await c.Get("api/op/teamup");
        Assert.Empty(empty["lines"]!.AsArray());
        Assert.Null(empty["update"]);

        c.Rt.Parity.Here.Seen(a.Id);
        c.Rt.Parity.Here.Seen(b.Id);
        c.Rt.Parity.ConnStatus[a.Id] = ConnReply.NoFilters with { TeamUp = TeamUpWire.PartnerNotSearching };
        c.Rt.Parity.ConnStatus[b.Id] = ConnReply.NoFilters with { TeamUp = TeamUpWire.PartnerInTeamUp, UpdateNeeded = TeamUpWire.ReasonRelayUnsupported };

        var j = await c.Get("api/op/teamup");
        var lines = j["lines"]!.AsArray();
        Assert.Equal(2, lines.Count);
        Assert.Equal("partner_in_team_up", lines[0]!["state"]!.GetValue<string>());   // the one worth acting on first
        Assert.Equal("SAYLA", lines[0]!["card"]!.GetValue<string>());
        Assert.Equal("partner_not_searching", lines[1]!["state"]!.GetValue<string>());
        Assert.Equal("relay_unsupported", j["update"]!.GetValue<string>());
        // no ids, addresses or secrets in the answer
        var text = j.ToJsonString();
        Assert.DoesNotContain(a.Uid, text); Assert.DoesNotContain(a.Pilot.ToString(), text);

        // a card that is no longer in a cab is not listed
        c.Rt.Parity.Here.Drop(b.Id);
        j = await c.Get("api/op/teamup");
        Assert.Single(j["lines"]!.AsArray());
        Assert.Null(j["update"]);
    }

    [Fact]
    public async Task The_heartbeat_is_short_only_while_a_card_here_is_searching_or_waiting_for_a_partner()
    {
        await using var c = await TestClient.Start();
        var a = await CurrentRoomTests.MakeCard(c, 611, "AMURO");
        c.Rt.Parity.Here.Seen(a.Id);
        Assert.Equal(ClientParity.Heartbeat, c.Rt.Parity.NextHeartbeat());
        c.Rt.Parity.ConnStatus[a.Id] = ConnReply.NoFilters;
        Assert.Equal(ClientParity.Heartbeat, c.Rt.Parity.NextHeartbeat());
        c.Rt.Parity.ConnStatus[a.Id] = ConnReply.NoFilters with { TeamUp = TeamUpWire.Paired };
        Assert.Equal(ClientParity.SearchHeartbeat, c.Rt.Parity.NextHeartbeat());
        c.Rt.Parity.ConnStatus[a.Id] = ConnReply.NoFilters with { Search = new ConnSearch(3, 0, 0, null) };
        Assert.Equal(ClientParity.SearchHeartbeat, c.Rt.Parity.NextHeartbeat());
        Assert.True(ClientParity.SearchHeartbeat < ClientParity.Heartbeat);
    }

    [Fact]
    public void The_page_shows_one_plain_line_per_state_in_every_language_and_never_names_a_server_or_a_secret_feature()
    {
        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js"));
        var block = js[js.IndexOf("const TEAMUP_TEXT", StringComparison.Ordinal)..js.IndexOf("function showHookRequiredWarning", StringComparison.Ordinal)];
        Assert.Contains("/api/op/teamup", block);
        Assert.Contains("Your partner is waiting in Team Up.", block);
        Assert.Contains("Waiting for your partner to start searching", block);
        Assert.Contains("Partner found.", block);
        foreach (var bad in new[] { "roll" + "back", "relay", "TAG-WAIT", "world", "pilot" })
            Assert.DoesNotContain(bad, block, StringComparison.OrdinalIgnoreCase);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonNode.Parse(File.ReadAllText(Find("i18n/" + loc + ".json")))!.AsObject();
            foreach (var k in new[] { "partner_in_team_up", "waiting_partner", "other_mode", "paired", "card_line", "update_needed", "update_button" })
                Assert.False(string.IsNullOrWhiteSpace(t["extra.teamup_" + k]?.GetValue<string>()), loc + " " + k);
        }
    }
}
