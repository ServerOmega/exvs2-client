using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] Web UI bug hunt: burst names, room win-rate order, CSP-safe styles, polling pages that kept
/// rewriting translated labels, phone-width tables, untranslated connection-filter help, missing-asset 404.</summary>
public class WebUiBugHuntTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static Dictionary<string, string> En() => JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;

    [Fact]
    public void Burst_type_names_match_the_game_0_extend_1_fighting_2_shooting_everywhere()
    {
        var app = Asset("app.js");
        Assert.Contains("const BURST_NAMES = { 0: \"Extend\", 1: \"Fighting\", 2: \"Shooting\" };", app);
        Assert.Contains("v: p => burstName(b(p).burstType)", app);
        var play = Asset("cardplay.js");
        Assert.Contains("window.exvs2BurstName", play);
        Assert.DoesNotMatch(@"\d\s*:\s*""Covering""", play);
        Assert.DoesNotMatch(@"\d\s*:\s*""Covering""", app);
        // the triad partner's burst is a pick list with the same numbers, not a free 0-15 number box
        Assert.Contains("<select id=\"triad-burst\"><option value=\"0\">Extend</option><option value=\"1\">Fighting</option><option value=\"2\">Shooting</option></select>", play);
        Assert.DoesNotContain("triad-burst\", \"type=", play);
        // the same numbers the stats page and the card editor's burst chips already used
        Assert.Contains("const BURST = { 0: \"Extend\", 1: \"Fighting\", 2: \"Shooting\" };", Asset("stats.js"));
        Assert.Contains("{ id: 2, label: \"Shooting\" }, { id: 0, label: \"Extend\" }, { id: 1, label: \"Fighting\" }", Asset("cardedit.js"));
    }

    [Fact]
    public void Room_win_rate_reads_low_to_high_and_an_emptied_box_is_the_default()
    {
        var js = Asset("rooms.js");
        Assert.Contains("\"win rate \" + (r.winRateMin ?? 0) + \"–\" + (r.winRateMax ?? 100) + \"%\"", js);
        Assert.DoesNotContain("(r.winRateMax ?? 0) + \"–\" + (r.winRateMin ?? 100)", js);
        Assert.Contains("winRateUpper: v(\"rwhigh\") === \"\" ? 100 : +v(\"rwhigh\")", js);
    }

    [Fact]
    public void Seat_map_has_no_unused_state_table()
    {
        var js = Asset("parity.js");
        Assert.DoesNotContain("SEATSTATE", js);
        Assert.Contains("const SEATKIND = {", js);
    }

    [Fact]
    public void Scripts_never_set_a_style_attribute_the_csp_would_drop()
    {
        foreach (var n in new[] { "app.js", "parity.js", "cardedit.js", "cardplay.js", "social.js", "binds.js", "multicab.js", "rooms.js", "room.js", "stats.js", "history.js", "leaderboard.js", "event.js", "masterlist.js" })
        {
            var js = Asset(n);
            Assert.DoesNotMatch(new Regex(@"[{,]\s*style\s*:\s*[""'`]"), js);
            Assert.DoesNotContain("setAttribute(\"style\"", js);
        }
        Assert.Contains(".tables-import{margin:.75rem 0}", Asset("app.css"));
        Assert.Contains(".oe .oe-incab .oe-unlock{margin-left:.75rem}", Asset("cardedit.css"));
    }

    [Fact]
    public void Polling_pages_compare_their_own_text_not_the_translated_label()
    {
        var app = Asset("app.js");
        Assert.Contains("function setText(n, t) { if (!n || n._srcText === t) return false;", app);
        var parity = Asset("parity.js");
        Assert.DoesNotContain("r.pill.textContent !== text", parity);
        Assert.DoesNotContain("r.server.textContent !== srvText", parity);
        Assert.DoesNotContain("if (o.textContent !== t)", parity);
        Assert.Contains("if (setText(r.pill, text))", parity);
        // the nav is rebuilt only when the page or operator access changes, not on every 3 s status poll
        Assert.Contains("if (nav.dataset.key !== navKey)", app);
        // the missing-tables warning (with its import controls) is drawn once, not re-made every poll
        Assert.Contains("const sig = JSON.stringify([path, list.map(c => [c.path, c.name, c.written])]);", app);
        Assert.Contains("if (box.dataset.sig === sig) return;", app);
    }

    [Fact]
    public void Import_preview_enables_import_only_for_the_path_that_was_previewed()
    {
        var app = Asset("app.js");
        Assert.Contains("const sent = key(), r = await api(\"/api/op/import/preview\", req()); draw(r);", app);
        Assert.Contains("if (key() !== sent) { invalidate(); return; }", app);
        Assert.DoesNotContain("previewed = key(); const can", app);
    }

    [Fact]
    public void Setup_no_longer_has_a_region_step_or_cab_map_that_called_it()
    {
        // [2026-12-03] region is on My card / Settings; Setup's cab map (whose onAdded called drawSetupRegion) is gone
        var app = Asset("app.js");
        Assert.DoesNotContain("drawSetupRegion", app);
        Assert.DoesNotContain("data-step=\"region\"", Asset("setup.html"));
    }

    [Fact]
    public void Wide_tables_scroll_inside_their_card_on_phones_and_history_tables_are_wrapped()
    {
        var css = Asset("app.css");
        Assert.Contains("@media (max-width:699px){\n  main table:not(.cabtbl){display:block;max-width:100%;overflow-x:auto}", css);
        var play = Asset("cardplay.js");
        // [2026-11-23] 4: Battle history is match cards now (HistoryRedesignTests), not a table
        Assert.Equal(4, Regex.Matches(play, "<div class=\"scrollx\"><table class=\"tbl\"").Count);
    }

    [Fact]
    public void Connection_filter_help_and_combo_count_are_in_the_string_tables()
    {
        var en = En().Values.ToHashSet();
        var js = Asset("cardedit.js");
        foreach (Match m in Regex.Matches(js, @"\{ v: [^}]*?, d: ""([^""]+)"" \}"))
            Assert.Contains(m.Groups[1].Value, en);
        Assert.Contains("{0} bound", en);
        Assert.Contains("Default: off", en);
        // the stats line is two nodes, so each part matches its own pattern
        Assert.Contains("el(\"span\", { \"data-mo-count\": \"usage-battles-\" + want, text: (local ? `${d.battles} online battle(s) played here` : `${d.battles} battle(s) counted`) })", Asset("stats.js"));   // [2026-11-23] counts up (motion.js)
    }

    [Fact]
    public void Class_ids_show_the_games_class_names_on_leaderboards_and_current_room()
    {
        Assert.Contains("const CLASS_TIERS = { 1: \"Pilot\", 2: \"Valiant\", 3: \"Ace\", 4: \"Extreme\" };", Asset("app.js"));
        Assert.Contains("window.exvs2ClassName(cls)", Asset("leaderboard.js"));   // [2026-11-25 class-rank] one classCell: "Valiant 5"
        Assert.Contains("classCell(r.classId, r.grade)", Asset("leaderboard.js"));
        Assert.Contains("window.exvs2ClassName(s.classId)", Asset("room.js"));
        Assert.DoesNotContain("`Class ${s.classId}", Asset("room.js"));
    }

    [Fact]
    public async Task A_missing_named_asset_is_a_404_not_a_500()
    {
        await using var c = await TestClient.Start();
        var r = await c.Http.GetAsync("icons.svg");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("app.js")).StatusCode);
    }

    [Fact]
    public void Long_unbroken_text_wraps_on_phones_and_leaderboard_columns_can_shrink()
    {
        var css = Asset("app.css");
        Assert.Contains("#banner{overflow-wrap:anywhere}", css);
        Assert.Contains(".folder .hint{overflow-wrap:anywhere}", css);
        Assert.Contains("body[data-page=leaderboards] .lb-boards>*{min-width:0}", css);
    }

    [Fact]
    public void Battle_summary_and_pad_conflict_lines_translate_whole()
    {
        var play = Asset("cardplay.js");
        Assert.DoesNotContain("` for ${data.cardName}`", play);
        Assert.Contains("battles recorded for ${who} (live results", play);
        var en = En();
        Assert.Equal("{0} battles recorded for {1} (live results going forward, plus imported lifetime totals when present).", en["cardplay.x_battles_recorded_for_x_live"]);
        Assert.Equal("{0} and {1} both read {2}: one pad would move both.", en["binds.x_and_x_both_read_x"]);
        Assert.Equal("every pad (device blank or 16)", en["binds.every_pad_device_blank_or_16"]);
        foreach (var l in new[] { "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{l}.json"))!;
            foreach (var k in new[] { "cardplay.x_battles_recorded_for_x_live", "binds.x_and_x_both_read_x", "binds.every_pad_device_blank_or_16" })
                Assert.False(string.IsNullOrEmpty(t.GetValueOrDefault(k)), $"{l} {k}");
            Assert.DoesNotContain(" for ", t["cardplay.x_battles_recorded_for_x_live"]);
        }
    }

    [Fact]
    public void Split_warning_is_neutral_and_names_only_saved_servers()
    {
        // [2026-11-22] No built-in list of linked servers: the Client can't know which servers are federated.
        Assert.Null(CabMatchBook.LinkWarning(new (string, string?)[] { ("Mine", "my.example.invalid:28090"), ("Mine again", "http://my.example.invalid:28090/match") }));
        var w = CabMatchBook.LinkWarning(new (string, string?)[] { ("Server A", "http://203.0.113.10:28090/match"), ("Home", "192.168.1.5:28090") });
        Assert.Equal("Cabs here use more than one matchmaking server: Server A, Home. Cabs on different servers only match each other if those servers are linked.", w);
        Assert.DoesNotContain("can't match each other", Asset("app.js"));
        var en = En();
        Assert.Equal("Cabs here use more than one matchmaking server: {0}. Cabs on different servers only match each other if those servers are linked.", en["app.not_linked_to_the_other_servers_x"]);
        Assert.DoesNotContain(en.Values, v => v.Contains("can't match each other"));
    }

    [Fact]
    public async Task Startup_puts_the_active_servers_saved_tag_secret_back_in_place()
    {
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, "cardserver.json");
            var cfg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
            cfg["matchmaking"]!["label"] = "Sample Server A";
            File.WriteAllText(path, cfg.ToJsonString());
            var book = new ServerBook(Path.Combine(dir, "data"));
            book.SetSecret(book.Add("http://server-a.example.invalid:28090/match", "Sample Server A").Id, "fake-a-secret");
            book.SetSecret(book.Add("server-c.example.invalid:28090", "Sample TW").Id, "fake-tw-secret");
            File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "fake-tw-secret");   // the other server's secret left behind
        });
        Assert.Equal("fake-a-secret", File.ReadAllText(Path.Combine(c.Dir, "data", "tag.secret")).Trim());
        Assert.False(c.Rt.SyncLiveSecret());   // already in step: nothing to do
        Assert.DoesNotContain(c.Rt.Log.Since(0), x => x.Text.Contains("fake-"));
        Assert.Contains(c.Rt.Log.Since(0), x => x.Text.Contains("put back in place"));
    }

    [Fact]
    public async Task A_401_from_tag_marks_the_secret_rejected_and_a_success_clears_it()
    {
        var status = HttpStatusCode.Unauthorized;
        var watch = new Exvs2.CardServer.Core.Matchmaking.TagAuthWatch(new StubHandler(() => status));
        using var http = new HttpClient(watch);
        await http.GetAsync("http://mm.example.invalid/tag/friends/1");
        Assert.True(watch.Rejected);
        status = HttpStatusCode.ServiceUnavailable;
        await http.GetAsync("http://mm.example.invalid/tag/friends/1");
        Assert.True(watch.Rejected);   // a 5xx is "didn't answer", it doesn't clear or set it
        status = HttpStatusCode.OK;
        await http.GetAsync("http://mm.example.invalid/tag/friends/1");
        Assert.False(watch.Rejected);
        Assert.Contains("d.rejected ?", Asset("social.js"));
        Assert.Contains("d.rejected ?", Asset("rooms.js"));
        Assert.Equal(Exvs2.CardServer.Core.Matchmaking.TagAuthWatch.Message, En()["extra.tag_secret_rejected"]);
    }

    [Fact]
    public void Region_preview_is_the_name_and_its_tag_only_and_history_cells_wrap()
    {
        var app = Asset("app.js");
        Assert.DoesNotContain("text: \"no region shown\"", app);
        Assert.DoesNotContain("viaChip(server)", app);
        Assert.Contains("text: \"detecting…\"", app);
        Assert.False(En().ContainsKey("app.no_region_shown"));
        var css = Asset("cardplay.css");
        Assert.Contains(".hm-pname{overflow-wrap:anywhere", css);   // [2026-11-23] match cards: long names wrap
        Assert.Contains("hist-nonet", Asset("cardplay.js"));
    }

    [Fact]
    public void Player_list_hide_switch_is_gone_and_a_leftover_file_is_retired()
    {
        var dir = Directory.CreateTempSubdirectory("plhide").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "playerlist-hidden.json"), "[12345]");
            var store = new Exvs2.CardServer.Local.Parity.PlayerHideStore(dir);
            Assert.False(store.IsHidden(12345));
            Assert.False(store.IsHidden(67890));
            store.Set(12345, true);
            Assert.False(store.IsHidden(12345));
            Assert.False(File.Exists(Path.Combine(dir, "playerlist-hidden.json")));
            Assert.True(store.BackupPath is { } bak && File.Exists(bak));
        }
        finally { Directory.Delete(dir, true); }
        var js = Asset("parity.js");
        Assert.DoesNotContain("id: \"plshow\"", js);
        Assert.DoesNotContain("/api/card/playerlist", js);
    }

    [Theory]
    [InlineData("Cab 3 (Server B)", "Server C", "Cab 3")]
    [InlineData("Cab 1 (Server A)", "Server A", "Cab 1")]
    [InlineData("Cab 2 (Server C)", "Server C", "Cab 2")]
    [InlineData("Cab 5 (spare)", "Server C", "Cab 5 (spare)")]
    [InlineData("EXVS2IB_V29_P5", null, "EXVS2IB_V29_P5")]
    public void Cab_label_drops_a_stale_server_name_from_the_folder_name(string name, string? server, string want)
    {
        Assert.Equal(want, ClientCardSwitch.CabLabel(name, server, new[] { "Server A", "Server B", "Server C" }));
    }

    [Fact]
    public void Sign_in_list_is_one_merged_list_with_tags_a_cap_and_forget()
    {
        var app = Asset("app.js");
        Assert.DoesNotContain("text: \"Recently used in this browser\"", app);
        Assert.DoesNotContain("text: \"Saved cards on this PC\"", app);
        Assert.Contains("text: \"Your cards\"", app);
        Assert.Contains("const TOP = 5;", app);
        Assert.Contains("`Show all (${shownList.length})`", app);
        Assert.Contains("text: \"Forget\"", app);
        Assert.Contains("x.rank - y.rank", app);
        // picking a card still needs the access code or the cab-folder sign-in
        Assert.Contains("text: \"Enter access code\", onclick: () => askCode(title, c.masked)", app);
        Assert.Contains("folderLogin(e.target, cab.folderId, cab.folderName)", app);
        Assert.DoesNotContain("accessCode", app[app.IndexOf("const cards = new Map();")..app.IndexOf("const signOut")]);
        foreach (var k in new[] { "app.your_cards", "app.recent", "app.forget", "app.show_all_x", "app.filter_cards", "app.show_fewer", "app.show_n_from_removed_cabs", "app.forget_cards_from_removed_cabs", "app.forget_from_this_sign_in", "app.forget_n_from_removed_cabs" })
            Assert.True(En().ContainsKey(k), k);
        Assert.Equal("Show all ({0})", En()["app.show_all_x"]);
        Assert.Contains("whenCard(c.created) || \"Unknown\"", app);
        Assert.Contains("whenCard(c.lastUsed) || \"Never\"", app);
        Assert.Contains("pick-dates muted", app);
    }

    [Fact]
    public void Sign_in_show_all_stays_open_across_the_list_refresh()
    {
        var app = Asset("app.js");
        var draw = app[app.IndexOf("const drawPicks = async", StringComparison.Ordinal)..];
        draw = draw[..draw.IndexOf("\n  const signOut", StringComparison.Ordinal)];
        // the 3-second refresh used to rebuild the list with all = false, which collapsed Show all
        Assert.DoesNotContain("let all = false", draw);
        Assert.Contains("let all = !!drawPicks._showAll, q = drawPicks._filter || \"\"", draw);
        Assert.Contains("drawPicks._showAll = all", draw);
        Assert.Contains("drawPicks._filter = q", draw);
        Assert.Contains("search.value = q", draw);
        // leaving My card stops the refresh so a later visit starts collapsed
        Assert.Contains("clearInterval(drawPicks._timer)", draw);
        Assert.Contains("if (!live) { clearInterval(drawPicks._timer); drawPicks._timer = 0; return; }", draw);
    }

    [Fact]
    public void Cards_in_cabs_has_import_on_the_add_row_and_home_has_auto_tap()
    {
        var html = Asset("cabs.html");
        var addAt = html.IndexOf("id=\"cv-addrow\"", StringComparison.Ordinal);
        Assert.True(addAt >= 0);
        var add = html.Substring(addAt, html.IndexOf("Remove takes a card", StringComparison.Ordinal) - addAt);
        Assert.Contains("Add a card", add);
        Assert.Contains("Import a card", add);
        Assert.Contains("Save a cab's card", add);
        Assert.Contains("Make a new card", add);
        Assert.Contains("From a card backup file", add);
        Assert.Contains("id=\"cv-file\"", add);
        Assert.Contains("id=\"cv-import\"", add);
        Assert.Contains(">Import<", add);
        Assert.DoesNotContain("Restore from backup file", add);
        Assert.DoesNotContain("Add new random card", add);
        Assert.DoesNotContain("<h3>Saved cards</h3>", html);
        var js = Asset("cardvault.js");
        Assert.Contains("Never used", js);
        Assert.DoesNotContain("card-more", js);
        Assert.Contains("text: \"Rename\"", js);
        Assert.DoesNotContain("Remove from list", js);
        Assert.Contains("append(\"Remove\")", js);
        Assert.Contains("cv-rowacts", js);
        Assert.Contains("Its stats stay on the card server.", js);
        Assert.Contains("This card is in ", js);
        Assert.Contains("Swap it out first.", js);
        var home = Asset("home.js");
        Assert.Contains("/api/op/vault/autotap", home);
        Assert.Contains("Tap my card automatically", home);
        Assert.Contains("Tap my card automatically", js);
    }

    [Fact]
    public void Add_a_card_is_wired_even_if_the_list_fails_to_load_and_the_three_choices_keep_their_apis()
    {
        var js = Asset("cardvault.js");
        Assert.Contains("const load = async () => draw(await api(\"/api/op/vault\"", js);
        var initAt = js.IndexOf("async function init()", StringComparison.Ordinal);
        Assert.True(initAt >= 0);
        var init = js[initAt..];
        var addAt = init.IndexOf("cv-addbtn", StringComparison.Ordinal);
        var loadAt = init.IndexOf("await load()", StringComparison.Ordinal);
        Assert.True(addAt >= 0 && loadAt >= 0 && addAt < loadAt,
            "Add a card must be wired before the first load, so a missing or failed load cannot leave the button dead.");
        Assert.Contains("addBtn.addEventListener(\"click\"", init);
        Assert.Contains("addPanel.hidden = !open", init);
        // the three choices still use the existing APIs
        Assert.Contains("id=\"cv-choice-save\"", Asset("cabs.html"));
        Assert.Contains("id=\"cv-choice-new\"", Asset("cabs.html"));
        Assert.Contains("id=\"cv-choice-import\"", Asset("cabs.html"));
        var multi = Asset("multicab.js");
        Assert.Contains("/api/op/cards/add-current", multi);
        Assert.Contains("$(\"#mc-addcur\")", multi);
        Assert.Contains("/api/op/cards/add-random", multi);
        Assert.Contains("$(\"#mc-addrand\")", multi);
        Assert.Contains("/api/op/vault/import-preview", js);
        Assert.Contains("/api/op/vault/import", js);
        Assert.Contains("$(\"#cv-import\")", js);
        var css = Asset("app.css");
        Assert.DoesNotContain("cv-rowacts button{flex:1 1 calc(50% - 8px);min-width:6.5rem}", css);
        Assert.Contains("cv-rowacts button,.cv-confirm-acts button{flex:0 0 auto;width:auto;min-width:0;max-width:100%}", css);
    }

    [Fact]
    public void My_card_and_cabs_import_paths_still_use_the_same_endpoints()
    {
        var app = Asset("app.js");
        Assert.Contains("/api/op/import/preview", app);
        Assert.Contains("/api/op/import", app);
        Assert.Contains("function importPanel", app);
        var vault = Asset("cardvault.js");
        Assert.Contains("/api/op/vault/import-preview", vault);
        Assert.Contains("/api/op/vault/import", vault);
        Assert.Contains("$(\"#cv-import\")", vault);
        Assert.Contains("$(\"#cv-file\")", vault);
        Assert.Contains("$(\"#cv-ipass\")", vault);
        var settings = Asset("settings.html") + Asset("setup.html");
        Assert.Contains("id=\"impgo\"", settings);
        Assert.Contains("How to import", settings);
    }

    [Theory]
    [InlineData("/cabs", null)]
    [InlineData("/games", null)]   // [2026-12-13] /games redirects to /cabs
    [InlineData("/binds", "controls")]
    [InlineData("/controls", "controls")]
    [InlineData("/patches", "hook")]
    [InlineData("/updates", "updates")]
    [InlineData("/logs", "log")]
    [InlineData("/log", "log")]
    [InlineData("/servers", null)]
    public void Moved_pages_map_to_their_settings_sub_tab(string path, string? tab)
    {
        Assert.Equal(tab, ClientWeb.SettingsTabFor(path));
        if (tab is not null) Assert.Contains(tab, ClientWeb.SettingsTabs);
    }

    [Fact]
    public void Only_a_top_level_browser_navigation_is_redirected_to_settings()
    {
        HttpRequest Req(string? dest, string accept, string query = "")
        {
            var h = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            if (dest is not null) h.Request.Headers["Sec-Fetch-Dest"] = dest;
            h.Request.Headers.Accept = accept;
            h.Request.QueryString = new QueryString(query);
            return h.Request;
        }
        Assert.True(ClientWeb.WantsRedirect(Req("document", "text/html")));
        Assert.False(ClientWeb.WantsRedirect(Req("iframe", "text/html")));
        Assert.False(ClientWeb.WantsRedirect(Req("document", "text/html", "?embed=1")));
        Assert.False(ClientWeb.WantsRedirect(Req(null, "*/*")));
        Assert.True(ClientWeb.WantsRedirect(Req(null, "text/html,application/xhtml+xml")));
        var js = Asset("settings-tabs.js");
        Assert.Contains("if (frame) { frame.remove(); frame = null; }", js);   // leaving a page tab stops its pollers
        Assert.Contains("[\"log\", \"Log\", \"/logs\"]", js);
        Assert.Contains("history.pushState", js);
        Assert.Contains("const EMBED = window.top !== window.self", Asset("app.js"));
        Assert.Contains("data-stab=\"import\"", Asset("settings.html"));
        Assert.Contains("ClientCardSwitch.CabDisplayName", File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "ClientShell.cs")));
        Assert.Contains("\"/cabs?cab=\"", File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "ClientShell.cs")));
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    [Fact]
    public void Rooms_page_has_join_on_top_then_make_left_and_today_right()
    {
        var html = Asset("rooms.html");
        int join = html.IndexOf("id=\"joinsec\""), cols = html.IndexOf("class=\"rooms-cols\""), make = html.IndexOf("id=\"makesec\""), today = html.IndexOf("id=\"today\"");
        Assert.True(join < cols && cols < make && make < today, $"{join} {cols} {make} {today}");
        Assert.Contains("body[data-page=rooms] #makesec .grid2{grid-template-columns:repeat(2,minmax(0,1fr))}", Asset("cardedit.css"));
    }

    [Fact]
    public void Cab_settings_are_split_into_sub_tabs_with_one_preview_and_dirty_dots()
    {
        var js = Asset("app.js");
        foreach (var t in new[] { "[[\"play\", \"Play\", playKids]", "[\"controls\", \"Controls\", [", "[\"net\", \"Card & Network\", netKids]", "[\"advanced\", \"Advanced\", advKids]" })
            Assert.Contains(t, js);
        Assert.Contains("panes.forEach(p => p.hidden = p.dataset.ftab !== id)", js);   // hidden, not removed: edits survive
        Assert.Contains("btns[i].classList.toggle(\"dirty\"", js);
        Assert.Contains("get(\"tab\") || \"\") || \"play\"", js);
        Assert.Contains("folder-foot", js);
        Assert.Contains(".folder-tabs .tab.dirty::after", Asset("app.css"));
        var parity = Asset("parity.js");
        Assert.Contains("apply(initial(), false)", parity);   // [2026-12-13] Cabs tabs: a #hash, then ?cab=, then the session tab, then Cabs
        Assert.Contains("await openSettings(wantCab)", parity);
        foreach (var f in new[] { "app.js", "parity.js", "cabs.html", "games.html" })
            Assert.DoesNotContain("can't match each other", Asset(f));
    }


    [Fact]
    public void Stats_page_has_suit_usage_player_level_and_class_rate_tabs()
    {
        var html = Asset("stats.html");
        Assert.Contains("id=\"stattabs\"", html);
        Assert.Contains("data-stattab=\"suits\" hidden><h2>Suit usage</h2>", html);   // [2026-11-22] Combat is first now
        Assert.Contains("data-stattab=\"level\" hidden><h2>Player level</h2>", html);
        Assert.Contains("data-stattab=\"class\" hidden><h2>Class rate</h2>", html);
        Assert.Contains("id=\"usagesrc\"", html);   // [2026-12-13] the Server menu stays inside Suit usage
        Assert.Contains("id=\"burstrows\"", html[html.IndexOf("data-stattab=\"suits\"")..html.IndexOf("data-stattab=\"level\"")]);
        var js = Asset("stats.js");
        Assert.Contains("|| \"profile\"", js);   // [2026-12-13 profile tab] Profile is the default tab
        Assert.Contains("history.replaceState(null, \"\", location.pathname + location.search + \"#\" + id)", js);
    }

    sealed class StubHandler(Func<HttpStatusCode> code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code()) { Content = new StringContent("{}") });
    }
}

public sealed class WebUiBatchNov22Tests
{
    private static string Www(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public void Servers_page_has_tabs_totals_and_strict_wired()
    {
        var html = Www("players.html"); var app = Www("app.js"); var card = Www("cardedit.js");
        Assert.Contains("id=\"srvtabs\"", html); Assert.Contains("data-srvtab=\"connection\"", html); Assert.Contains("data-srvtab=\"master\"", html);
        Assert.Contains("Matchmaking in Mix", app); Assert.Contains("Matchmaking in Class", app); Assert.Contains("Searching for a partner in Class", app);
        Assert.Contains("wired-strict", card); Assert.Contains("strictWired", card);
    }

    [Fact]
    public void My_card_focuses_player_settings_and_keeps_legacy_triad_reachable()
    {
        var html = Www("card.html"); var card = Www("cardedit.js");
        Assert.DoesNotContain("Recent results", html); Assert.DoesNotContain("Friends and Teams", html); Assert.DoesNotContain("profile-card", html);
        Assert.Contains("\"Triad\"", card); Assert.Contains("plcard-host", card); Assert.Contains("VS. Route Battle", card);
    }

    [Fact]
    public void Strict_wired_is_kept_only_for_wired_only()
    {
        Assert.True(new Exvs2.CardServer.Local.Parity.ConnPrefs("wired-only", 0, false, false, true).StrictWired);
        var dir = Directory.CreateTempSubdirectory();
        var store = new Exvs2.CardServer.Local.Parity.ConnFilterStore(dir.FullName);
        store.Set(7, new Exvs2.CardServer.Local.Parity.ConnPrefs("anyone", 0, false, false, true));
        Assert.False(store.Prefs(7).StrictWired);
        store.Set(7, new Exvs2.CardServer.Local.Parity.ConnPrefs("wired-only", 0, false, false, true));
        Assert.True(store.Prefs(7).StrictWired);
    }
}
