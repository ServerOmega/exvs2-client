using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21] Batch UI fixes: Leaderboards layout, no HEADING/CONTENT labels, hideable Master list, Cabs sub-tabs.</summary>
public class BatchFixesUiTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Leaderboards_are_wide_with_level_and_class_side_by_side()
    {
        var html = Asset("leaderboard.html");
        var css = Asset("app.css");
        Assert.Contains("class=\"lb-boards\"", html);
        Assert.DoesNotContain("HEADING", html);
        Assert.DoesNotContain("CONTENT", html);
        Assert.Contains("body[data-page=leaderboards] main", css);
        Assert.Contains("max-width:min(1600px,100%)", css);
        Assert.Contains("body[data-page=leaderboards] .lb-boards{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr)", css);
        // [2026-11-22] Player level spans both columns, so "Suit rank" can't land on top of Class rate
        Assert.Contains("body[data-page=leaderboards] .lb-boards>.lb-wide{grid-column:1/-1}", css);
        Assert.Contains("<div class=\"lb-wide\"><h4>Player level</h4><div class=\"scrollx\">", html);
        Assert.Contains("Player level", html);
        Assert.Contains("Class rate (solo)", html);
    }

    [Fact]
    public void Vs_mobile_panels_do_not_show_heading_or_content_labels()
    {
        foreach (var n in new[] { "leaderboard.html", "card.html", "cardedit.js", "cardplay.js", "history.html", "stats.html", "friends.html" })
        {
            var t = Asset(n);
            Assert.DoesNotContain("HEADING", t);
            Assert.DoesNotContain("oe-hlabel\">CONTENT", t);
            Assert.DoesNotContain("text: \"CONTENT\"", t);
            Assert.DoesNotContain("text: \"HEADING\"", t);
        }
        Assert.Contains(".oe .oe-hlabel{display:none}", Asset("cardedit.css"));
    }

    [Fact]
    public void Master_list_has_its_own_tab_on_Servers()
    {
        var html = Asset("players.html");
        var js = Asset("masterlist.js");
        Assert.Contains("id=\"mlsec\" data-srvtab=\"master\" hidden", html);
        Assert.DoesNotContain("id=\"mltoggle\"", html);
        Assert.Contains("id=\"mlbody\"", html);
        Assert.Contains("exvs2.masterlist.open", js);
        Assert.Contains("localStorage.getItem(ML_KEY) !== \"0\"", js);
        Assert.Contains("btn.textContent = on ? \"Hide\" : \"Show\"", js);
        Assert.Contains("setMlOpen(mlOpen())", js);
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: the 2026-12-13 Cabs facelift dropped the cab table and the Game folders tab")]
    public void Cabs_page_has_sub_tabs_above_the_panels_and_keeps_the_startup_strip()
    {
        var html = Asset("cabs.html");
        var js = Asset("parity.js");
        var css = Asset("app.css");
        var orderAt = html.IndexOf("id=\"order\"", StringComparison.Ordinal);
        var tabsAt = html.IndexOf("id=\"cabtabs\"", StringComparison.Ordinal);
        var seatAt = html.IndexOf("id=\"seatcard\"", StringComparison.Ordinal);
        Assert.True(orderAt >= 0 && tabsAt > orderAt && seatAt > tabsAt, "startup strip, then tabs, then Seat map panel");
        Assert.Contains("data-tab=\"folders\"", html);
        Assert.Contains("data-tab=\"seatmap\"", html);
        Assert.True(html.IndexOf("data-tab=\"folders\"", StringComparison.Ordinal) < html.IndexOf("data-tab=\"seatmap\"", StringComparison.Ordinal), "Game folders is the first tab");
        Assert.Contains("data-tab=\"cards\"", html);
        Assert.Contains("data-tab=\"ips\"", html);
        Assert.Contains("data-cabtab=\"seatmap\"", html);
        Assert.Contains("data-cabtab=\"folders\"", html);
        Assert.Contains("data-cabtab=\"cards\"", html);
        Assert.Contains("data-cabtab=\"ips\"", html);
        Assert.Contains("id=\"cabfolders\"", html);
        Assert.DoesNotContain("id=\"mc-cards\" hidden", html);
        Assert.DoesNotContain("id=\"mc-ips\" hidden", html);
        Assert.Contains(".tabs{", css);
        Assert.Contains(".tab.on{background:var(--brand)", css);
        Assert.Contains("function mountCabTabs()", js);
        Assert.Contains("exvs2.cabs.tab", js);
        Assert.Contains("fromHash() || fromStore() || \"folders\"", js);
        Assert.Contains("#seatmap", js);
        Assert.Contains("\"multi-cab\": \"ips\"", js);
        Assert.Contains("mountCabTabs();", js);
        Assert.Contains("href=\"/cabs#ips\"", Asset("setup.html"));
        Assert.Contains("href=\"/cabs#folders\"", Asset("setup.html"));
    }

    [Fact]
    public void Servers_page_can_cancel_a_pending_switch()
    {
        var html = Asset("players.html");
        var js = Asset("app.js");
        Assert.Contains("id=\"srvcancel\"", html);
        Assert.Contains("Cancel, stay on the current server", html);
        Assert.Contains("/api/op/servers/switch-cancel", js);
        Assert.Contains("Cancel, stay on ${r.pending.currentLabel", js);
        Assert.Contains("Switches after the match", js);
        Assert.Contains("add(\"Cancel\", cancelPending)", js);
        Assert.Contains("id=\"srvnow\"", html);
    }

    [Fact]
    public void Game_folders_offers_cleanup_or_resume_for_leftover_creating_folders()
    {
        foreach (var page in new[] { "games.html", "cabs.html" })
        {
            var html = Asset(page);
            Assert.Contains("id=\"mc-leftovers\"", html);
            Assert.Contains("id=\"mc-linked\"", html);
            Assert.Contains("Create cab folders from main folder", html);
            Assert.Contains("id=\"mc-status\"", html);
            Assert.Single(Regex.Matches(html, "id=\"mc-linked\""));
            Assert.Single(Regex.Matches(html, "id=\"mc-main\""));
            Assert.Single(Regex.Matches(html, "id=\"addfolderbtn\""));
        }
        var js = Asset("multicab.js");
        Assert.Contains("/api/op/linked/cleanup", js);
        Assert.Contains("/api/op/linked/resume", js);
        Assert.Contains("Clean up", js);
        Assert.Contains("Resume", js);
        Assert.Contains("Half-made cab folders", js);
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: pins the cab table, hint copy and tabs the 2026-12-13 Cabs facelift replaced")]
    public void Cabs_game_folders_has_multicab_creator_add_folder_and_empty_hint()
    {
        var cabs = Asset("cabs.html");
        var games = Asset("games.html");
        var js = Asset("multicab.js");
        var app = Asset("app.js");
        var parity = Asset("parity.js");
        var settings = Asset("settings.html");
        const string hint = "Add your main game folder first (Add folder), then create extra cabs from it.";
        Assert.Contains(hint, cabs);
        Assert.Contains(hint, games);
        Assert.Contains("id=\"mc-empty\"", cabs);
        Assert.Contains("id=\"mc-empty\"", games);
        Assert.Contains("id=\"addfolderbtn\"", cabs);
        Assert.Contains("id=\"addform\"", cabs);
        Assert.Contains("class=\"browse\"", cabs);
        Assert.Contains("if (document.querySelector(\"#mc-linked\")) linkedPage()", js);
        Assert.DoesNotContain("if (p === \"games\") linkedPage()", js);
        Assert.Contains("root.querySelector", js);
        Assert.Contains("window.exvs2RefreshLinked", js);
        Assert.Contains("function bindAddFolder", app);
        Assert.Contains("bindAddFolder(", parity);
        Assert.Contains("No game folders yet. Press Add folder.", parity);
        Assert.Contains("href=\"/games\"", settings);
        Assert.Contains("<a class=\"btn\" href=\"/games\">Game folders</a>", settings);
        Assert.Contains("[\"games\", \"Game folders\", \"/games\"]", Asset("settings-tabs.js"));
        Assert.Contains("#cabfolders .addfolder-row", Asset("app.css"));
    }

    [Fact]
    public void Connection_settings_are_on_the_card_editor_and_shared_with_Servers()
    {
        var servers = Asset("players.html");
        var edit = Asset("cardedit.js");
        Assert.Contains("id=\"srvconn\"", servers);
        Assert.Contains("id=\"srvconn-body\"", servers);
        Assert.Contains("/cardedit.js", servers);
        Assert.Contains("/cardedit.css", servers);
        Assert.DoesNotContain("HEADING", servers);
        Assert.DoesNotContain("HEADING", edit);
        Assert.Contains("exvs2MountConnection", edit);
        Assert.Contains("tConnectionPanel", edit);
        Assert.Contains("const tConnection = () => tConnectionPanel();", edit);
        Assert.DoesNotContain("Open Match preferences on Servers", edit);
        Assert.Contains("The same controls are on", servers);
        Assert.Contains("Auto, detected from your connection", edit);
        Assert.Contains("on Servers uses it.", edit);
        Assert.Contains("exvs2MountConnection(connHost)", Asset("app.js"));
    }

    [Fact]
    public void Current_room_auto_open_has_a_settings_toggle_and_an_Open_toast()
    {
        var app = Asset("app.js");
        var css = Asset("app.css");
        Assert.Contains("Open Current room when a match starts", Asset("settings.html"));
        Assert.Contains("id=\"roomauto\"", Asset("settings.html"));
        Assert.Contains("id=\"roomauto\"", Asset("room.html"));
        Assert.Contains("text: \"Open\"", app);
        Assert.Contains(".roomtoast", css);
        Assert.Contains("midEdit()", app);
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: pins the cab table, hint copy and tabs the 2026-12-13 Cabs facelift replaced")]
    public void Cabs_and_game_folders_have_a_matchmaking_server_choice()
    {
        var games = Asset("games.html");
        var cabs = Asset("cabs.html");
        var js = Asset("app.js");
        var parity = Asset("parity.js");
        Assert.Contains("Matchmaking server", games);
        Assert.Contains("id=\"matchsplit\"", games);
        Assert.Contains("id=\"matchsplit\"", cabs);
        Assert.Contains("/api/op/games/match-server", js);
        Assert.Contains("Client default", js);
        Assert.Contains("Takes effect next cab start", js);
        Assert.Contains("Cabs on different servers only match each other if those servers are linked (federated).", js);
        Assert.DoesNotContain("can't match each other", js);
        Assert.Contains("seatserver", parity);
        Assert.Contains("next start:", parity);
        Assert.Contains("function showTablesWarning", js);
        Assert.Contains("/api/op/data/import", js);
        Assert.Contains("Game tables file needed", js);
        Assert.Contains("Import from an earlier Client", js);
        Assert.Contains("config.ini Server=", js);
        var edit = Asset("cardedit.js");
        Assert.Contains("/api/card/unlock", edit);
        Assert.Contains("Unlock", edit);
        Assert.Contains("id=\"mc-sessions\"", cabs);
        Assert.Contains("/api/op/cards/unlock", Asset("multicab.js"));
    }
}
