using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-15] Players page: a player who has a filter on that this Client's players can't meet gets a plain "can't connect because of a
/// filter" note. The matchmaker lists each player's filters in force; the Client works out the yes/no and the page only gets that.</summary>
public sealed class PlayerFilterNoteTests
{
    private static ConnReply Viewer(string effective = "wired", int bars = 4, string region = "NA", bool barsFilter = true, bool regionFilter = true, bool enabled = true,
        string reported = "wired", string probe = "stable") =>
        new(enabled, 0, null, 0, reported, effective, "anyone", probe, 0, 0, 0, 10, 0) { Bars = bars, Region = region, BarsFilter = barsFilter, RegionFilter = regionFilter };

    private static PlayerRow Row(string name, string state = "searching", string region = "", JsonNode? filters = null)
    {
        var o = new JsonObject { ["name"] = name, ["state"] = state, ["mode"] = "mix-match", ["connection"] = "wifi", ["quality"] = "unknown", ["region"] = region };
        if (filters is not null) o["filters"] = filters.DeepClone();
        return PlayerListClient.Clean(o);
    }

    private static JsonNode F(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void The_matchmakers_filters_are_read_and_cleaned()
    {
        Assert.Null(PlayerFilters.Clean(null));
        Assert.Null(PlayerFilters.Clean(F("{}")));
        Assert.Null(PlayerFilters.Clean(F("{\"wired\":\"anyone\",\"minBars\":2,\"sameRegion\":false}")));          // nothing that filters
        Assert.Equal(new PlayerFilters("only", 0, false), PlayerFilters.Clean(F("{\"wired\":\"Only\"}")));
        Assert.Equal(new PlayerFilters("no-wifi", 4, true), PlayerFilters.Clean(F("{\"wired\":\"no-wifi\",\"minBars\":4,\"sameRegion\":true,\"ip\":\"x\"}")));
        Assert.Null(Row("A").Filters);
        Assert.Equal(new PlayerFilters("only", 0, false), Row("B", filters: F("{\"wired\":\"only\"}")).Filters);
    }

    [Fact]
    public void A_wired_only_player_cant_be_met_from_wifi_or_unknown_but_can_from_wired()
    {
        var f = new PlayerFilters("only", 0, false);
        Assert.True(f.Blocks(Viewer("wifi", reported: "wifi"), ""));
        Assert.True(f.Blocks(Viewer("unknown", reported: "unknown", probe: "none"), ""));
        Assert.False(f.Blocks(Viewer("wired"), ""));
        Assert.False(f.Blocks(Viewer("unknown", reported: "wired", probe: "checking"), ""));   // server check not done yet: no verdict, no note
        Assert.True(f.Blocks(Viewer("unknown", reported: "wired", probe: "wireless-like"), ""));
    }

    [Fact]
    public void A_wired_first_player_only_turns_away_wifi()
    {
        var f = new PlayerFilters("no-wifi", 0, false);
        Assert.True(f.Blocks(Viewer("wifi", reported: "wifi"), ""));
        Assert.False(f.Blocks(Viewer("unknown", reported: "unknown", probe: "none"), ""));
        Assert.False(f.Blocks(Viewer("wired"), ""));
    }

    [Fact]
    public void Minimum_bars_and_same_region_count_only_when_the_server_uses_them_and_the_numbers_are_known()
    {
        var bars = new PlayerFilters("", 4, false);
        Assert.True(bars.Blocks(Viewer(bars: 3), ""));
        Assert.False(bars.Blocks(Viewer(bars: 4), ""));
        Assert.False(bars.Blocks(Viewer(bars: 0), ""));                     // not measured yet
        Assert.False(bars.Blocks(Viewer(bars: 1, barsFilter: false), ""));  // this server ignores minimum bars

        var reg = new PlayerFilters("", 0, true);
        Assert.True(reg.Blocks(Viewer(region: "NA"), "EU"));
        Assert.False(reg.Blocks(Viewer(region: "NA"), "na"));
        Assert.False(reg.Blocks(Viewer(region: "NA"), ""));                 // their region is None: counts as any
        Assert.False(reg.Blocks(Viewer(region: ""), "EU"));                 // ours unknown
        Assert.False(reg.Blocks(Viewer(region: "NA", regionFilter: false), "EU"));
    }

    [Fact]
    public void A_server_without_filters_never_blocks()
    {
        Assert.False(new PlayerFilters("only", 5, true).Blocks(Viewer("wifi", 1, "NA", enabled: false), "EU"));
        Assert.False(new PlayerFilters("only", 5, true).Blocks(ConnReply.NoFilters, "EU"));
    }

    [Fact]
    public void Rows_are_marked_only_when_every_card_here_is_kept_apart_and_the_page_never_gets_the_filter()
    {
        var wiredOnly = F("{\"wired\":\"only\"}");
        var rows = new List<PlayerRow>
        {
            Row("FILTERED", filters: wiredOnly),
            Row("OPEN"),
            Row("BUSY", state: "in_match", filters: wiredOnly),
            Row("MINE", filters: wiredOnly),
            Row("LOOSE", filters: F("{\"minBars\":3}")),
        };
        var wifi = Viewer("wifi", 4, reported: "wifi");
        var wired = Viewer("wired", 4);
        var own = new HashSet<string> { "MINE" };

        var one = PlayerFilters.Mark(rows, new[] { wifi }, own);
        Assert.Equal(new[] { "FILTERED" }, one.Where(r => r.BlockedByFilter).Select(r => r.Name));   // in a match, own card, and a filter this Client meets are left alone

        // a second card on a wired cab can still meet them, so no note
        Assert.DoesNotContain(PlayerFilters.Mark(rows, new[] { wifi, wired }, own), r => r.BlockedByFilter);
        // nothing known about this Client's players: nothing marked
        Assert.DoesNotContain(PlayerFilters.Mark(rows, Array.Empty<ConnReply>(), own), r => r.BlockedByFilter);

        // JSON for the page: only the yes, and only on the marked row; never the filter itself
        var json = JsonSerializer.Serialize(one, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var arr = JsonNode.Parse(json)!.AsArray();
        Assert.True(arr[0]!["blockedByFilter"]!.GetValue<bool>());
        Assert.Null(arr[1]!["blockedByFilter"]);
        Assert.DoesNotContain("filters", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wired\":\"only", json);
    }

    [Fact]
    public void A_row_in_a_custom_room_is_not_marked()
    {
        var o = new JsonObject { ["name"] = "ROOMIE", ["state"] = "searching", ["connection"] = "wifi", ["quality"] = "unknown",
            ["filters"] = F("{\"wired\":\"only\"}"), ["room"] = F("{\"kind\":\"public\",\"id\":7,\"name\":\"Fun\"}") };
        var row = PlayerListClient.Clean(o);
        Assert.NotNull(row.Room);
        Assert.DoesNotContain(PlayerFilters.Mark(new[] { row }, new[] { Viewer("wifi", reported: "wifi") }, new HashSet<string>()), r => r.BlockedByFilter);
    }

    [Fact]
    public void The_note_is_in_the_page_and_in_every_language_table()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("p.blockedByFilter", js);
        Assert.Contains("You can't connect to this player because of a filter.", js);
        Assert.DoesNotContain("ollback", js);
        foreach (var loc in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!.AsObject();
            Assert.False(string.IsNullOrWhiteSpace(t["extra.pl_filter_note"]?.GetValue<string>()), loc);
            Assert.False(string.IsNullOrWhiteSpace(t["extra.pl_filter_note_tip"]?.GetValue<string>()), loc);
        }
    }

    private const string WifiReply = """
        {"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":0,"bars":true,"regionFilter":true},
         "connection":{"reported":"wifi","effective":"wifi","pref":"anyone","probe":"none","jitterMs":0,"spikeMs":0,"lossPercent":0,"samples":0}}
        """;

    // two searching players: one has a wired-only filter on, one has none; both rows also carry extra fields a page must never get
    private const string Players = """
        {"players":[
          {"name":"STRICT","state":"searching","mode":"mix-match","connection":"wired","quality":"stable","ip":"leak-check-address","filters":{"wired":"only","minBars":5}},
          {"name":"EASY","state":"searching","mode":"mix-match","connection":"wired","quality":"stable"}]}
        """;

    [Fact]
    public async Task The_players_api_marks_a_player_whose_filter_keeps_this_clients_card_apart_and_never_hands_out_the_filter()
    {
        var (c, mm) = await ParityWebTests.Start(Players);
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        mm.PresenceReply = WifiReply;
        await ParityWebTests.CardIn(c, FakeCard.Make(71));
        await ParityWebTests.Until(() => c.Rt.Parity.ConnStatus.Values.Any(v => v.Enabled && v.Effective == "wifi"));

        var api = await c.Get("api/players");
        var rows = api["server"]!["players"]!.AsArray();
        Assert.True(rows.Single(r => r!["name"]!.GetValue<string>() == "STRICT")!["blockedByFilter"]!.GetValue<bool>());
        Assert.Null(rows.Single(r => r!["name"]!.GetValue<string>() == "EASY")!["blockedByFilter"]);
        var text = api.ToJsonString();
        Assert.DoesNotContain("minBars", text);
        Assert.DoesNotContain("filters", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("leak-check-address", text);

        // once the matchmaker verifies this PC as wired, the same player can be met and the note goes away
        mm.PresenceReply = WifiReply.Replace("\"reported\":\"wifi\",\"effective\":\"wifi\"", "\"reported\":\"wired\",\"effective\":\"wired\"").Replace("\"probe\":\"none\"", "\"probe\":\"stable\"");
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        rows = (await c.Get("api/players"))["server"]!["players"]!.AsArray();
        Assert.Null(rows.Single(r => r!["name"]!.GetValue<string>() == "STRICT")!["blockedByFilter"]);   // wired now; bars: this card has none measured, so no claim
    }
}
