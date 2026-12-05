using System.Net;
using Exvs2.CardServer.Core.Game;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] The missing gamedata-defaults.json warning: plain words, the fix in the card, and a picked file is checked.</summary>
public class TablesWarningTests
{
    static string Asset(string n) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot", n));

    // Synthetic values only (not the real tables).
    const string Usable = """
    {"loadGameData":{"release_ms_id":[1,2],"free_matching_tables":[{"matching_rank":0,"matching_try_num":1,"seq_num":1,"make_room_flag":true}],
      "on_vs_info":{"rule_time_limit_class":100,"rule_time_limit_free":100,"rule_damage_level_team":1,"rule_damage_level_shuffle":1},"training_time_limit":5},
     "loadClassMatch":{"grade_thresholds":[{"team_type":0,"class_id":1,"grade_id":1,"max_rate":10,"min_rate":0}],
      "class_matching_pattern_table":[{"pattern_id":1}]},
     "loadRankMatch":{"rank_match_active":[{"team_type":1,"rank_zone":0,"matching_rank_zone":0}]},
     "loadBlackList":{"threshold_delayed_rtt":1,"max_blacklist_num":1}}
    """;

    [Fact]
    public void Validate_accepts_a_full_file_and_names_what_a_partial_one_lacks()
    {
        Assert.Empty(GameTables.Validate(Usable));
        Assert.Contains("it isn't valid JSON", GameTables.Validate("{nope"));
        var partial = GameTables.Validate("""{"loadGameData":{}}""");
        Assert.Contains("loadClassMatch is missing", partial);
        Assert.Contains("loadGameData has no suits (release_ms_id)", partial);
    }

    [Fact]
    public void A_cached_not_found_is_dropped_when_the_file_appears_without_an_import()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-tables-" + Guid.NewGuid().ToString("n")[..8]);
        var tables = Path.Combine(dir, GameTables.FileName);
        try
        {
            GameTables.ClearCache();
            Assert.False(GameTables.IsAvailable(tables));            // cached as "none"
            Directory.CreateDirectory(dir);
            File.WriteAllText(tables, Usable);                       // copied in by hand: no ClearCache
            Assert.True(GameTables.IsAvailable(tables));
            Assert.Equal("file", GameTables.SourceOf(tables));
            File.Delete(tables);                                     // a found file stays cached (no re-read per request)
            Assert.True(GameTables.IsAvailable(tables));
        }
        finally
        {
            GameTables.ClearCache();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Status_flags_missing_tables_and_a_picked_file_is_checked_then_installed()
    {
        var tables = Path.Combine(Path.GetTempPath(), "exvs2-tables-" + Guid.NewGuid().ToString("n")[..8], GameTables.FileName);
        await using var c = await TestClient.Start(dir =>
        {
            var p = Path.Combine(dir, "cardserver.json");
            var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p))!;
            j["gameData"]!["tablesPath"] = tables;
            File.WriteAllText(p, j.ToJsonString());
        });
        try
        {
            GameTables.ClearCache();
            var st = await c.Get("api/status");
            Assert.Equal(Path.GetFullPath(tables), st["tablesMissing"]!.GetValue<string>());
            var bad = await c.PostRaw("api/op/data/tables-file", new { json = """{"loadGameData":{}}""" });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("can't be used as gamedata-defaults.json", System.Text.Json.Nodes.JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["message"]!.GetValue<string>());
            Assert.False(File.Exists(tables));
            var ok = await c.Post("api/op/data/tables-file", new { json = Usable });
            Assert.False(ok["tablesMissing"]!.GetValue<bool>());
            Assert.True(File.Exists(tables));
            Assert.Null((await c.Get("api/status"))["tablesMissing"]);
        }
        finally
        {
            GameTables.ClearCache();
            try { Directory.Delete(Path.GetDirectoryName(tables)!, true); } catch { }
        }
    }

    [Fact]
    public void Warning_is_one_card_with_import_and_file_pick_and_the_path_only_in_details()
    {
        var js = Asset("app.js");
        Assert.Contains("Game tables file needed", js);
        Assert.Contains("This Client needs gamedata-defaults.json, the mode-select tables file (suit lists and class and rank match rules). It isn't included with the Client. Without it, cabs crash after a player picks a mode on the VERSUS select screen.", js);
        Assert.Contains("\"Import from an earlier Client\"", js);
        Assert.Contains("\"Choose a gamedata-defaults.json file\"", js);
        Assert.Contains("/api/op/data/tables-file", js);
        Assert.Contains("el(\"summary\", { text: \"Where the file goes\" })", js);
        Assert.DoesNotContain("gamedata-defaults.json is missing (${", js);
        Assert.DoesNotContain("tablesBannerFor", js);
        foreach (var loc in new[] { "en", "ja", "zh-Hant", "zh-Hans", "ko" })
        {
            var t = System.Text.Json.Nodes.JsonNode.Parse(Asset($"i18n/{loc}.json"))!.AsObject();
            foreach (var k in new[] { "app.game_tables_file_needed", "app.this_client_needs_gamedata_defaults", "app.import_from_an_earlier_client",
                                      "app.choose_a_gamedata_defaults_json", "app.where_the_file_goes", "server.that_file_can_t_be_used" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), $"{loc}: {k}");
            Assert.False(t.ContainsKey("app.gamedata_defaults_json_is_missing"));
        }
    }
}
