using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-11-19 user test: one nav everywhere (Play always there, Servers second, Event mode under Settings),
/// cache-busted assets, Add folder wired, and clearer My card sign-in.</summary>
public sealed class WebNavTests
{
    private static string Text(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);
    private static readonly string[] Pages = { "index", "card", "players", "games", "cabs", "replays", "binds", "patches", "updates", "settings", "logs", "setup", "event", "rooms", "stats", "leaderboard", "room", "history", "friends", "home" };

    [Fact]
    public void Every_page_has_the_same_nav_with_Play_and_Servers_second_and_no_Event_tab()
    {
        string? first = null, firstSide = null;
        foreach (var p in Pages)
        {
            var html = Text(p + ".html");
            var nav = Regex.Match(html, "<nav>.*?</nav>", RegexOptions.Singleline).Value;
            var side = Regex.Match(html, "<nav class=\"sidenav\">.*?</nav>", RegexOptions.Singleline).Value;
            Assert.False(string.IsNullOrEmpty(nav), p);
            Assert.False(string.IsNullOrEmpty(side), p + " sidebar");
            first ??= nav;
            firstSide ??= side;
            Assert.Equal(first, nav);
            Assert.Equal(firstSide, side);
            Assert.Contains("id=\"play\"", html);
            Assert.Contains("aria-label=\"Player pages\"", html);
            Assert.DoesNotContain("href=\"/event\"", nav);
            Assert.DoesNotContain("href=\"/event\"", side);
        }
        var hrefs = Regex.Matches(first!, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(new[] { "/home", "/room", "/players", "/cabs", "/settings" }, hrefs);
        var sideHrefs = Regex.Matches(firstSide!, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(new[] { "/card", "/history", "/friends", "/friends#teams", "/rooms", "/replays", "/leaderboards", "/stats" }, sideHrefs);
        Assert.Contains("id=\"evsave\"", Text("settings.html"));   // [2026-11-22] Event mode inline in Settings
        Assert.Contains("[\"/history\", \"Match history\", false, ", Text("app.js"));
        Assert.Contains("[\"/rooms\", \"Custom rooms\", false, ", Text("app.js"));
    }

    [Fact]
    public void App_js_builds_the_shared_nav_and_parity_js_no_longer_adds_links()
    {
        var js = Text("app.js");
        Assert.Contains("function renderNav()", js);
        Assert.Contains("function ensureShell()", js);
        Assert.Contains("\"/event\": \"/settings\"", js);
        // [2026-11-20 current room] Current room sits right after Home
        // [2026-12-01 web-UI-only Client] Home (operator) comes first: it is what the Client's own window used to show
        Assert.Matches("TOP_NAV = \\[\\s*\\[\"/home\", \"Home\", true, \"home\"\\], \\[\"/room\", \"Current room\", false, \"room\"\\], \\[\"/players\", \"Players\", false, \"playersrv\"\\]", js);
        Assert.DoesNotContain("[\"/servers\", \"Servers\"", js);   // [2026-12-08] Servers is a tab of Players
        Assert.Contains("[\"/friends\", \"Friends\", false, ", js);
        Assert.Contains("[\"/friends#teams\", \"Teams\", false, ", js);
        Assert.Contains("function navHere()", js);
        Assert.DoesNotContain("href: \"/event\"", Text("parity.js"));
    }

    [Fact]
    public void Friends_and_Teams_sidebar_entries_open_the_Friends_page()
    {
        var social = Text("social.js");
        Assert.Contains("tabFromLocation", social);
        Assert.Contains("rememberTab", social);
        Assert.Contains("/friends", social);
        Assert.Contains("?tab=", social);
        Assert.Contains("#teams", social);
        Assert.Contains("#friends", social);
        var css = Text("app.css");
        Assert.Contains(".shell{", css);
        Assert.Contains(".sidenav{", css);
        Assert.Contains("@media (max-width:799px)", css);
    }

    [Fact]
    public void Pages_link_scripts_and_styles_with_the_build_version()
    {
        Assert.False(string.IsNullOrEmpty(ClientWeb.AssetVersion));
        foreach (var p in Pages)
        {
            var html = Text(p + ".html");
            Assert.Contains($"src=\"/app.js?v={ClientWeb.AssetVersion}\"", html);
            Assert.DoesNotMatch("(src|href)=\"/[A-Za-z0-9_-]+\\.(js|css)\"", html);
        }
        Assert.Equal("<script src=\"/x.js?v=" + ClientWeb.AssetVersion + "\"></script>",
            Encoding.UTF8.GetString(ClientWeb.VersionAssetLinks(Encoding.UTF8.GetBytes("<script src=\"/x.js\"></script>"))));
        Assert.StartsWith("\"use strict\"", Text("app.js"));   // non-HTML assets are untouched
    }

    [Fact]
    public void Game_folders_add_form_is_wired()
    {
        var games = Text("games.html"); var cabs = Text("cabs.html"); var js = Text("app.js");
        Assert.Contains("id=\"addform\"", games);
        Assert.Contains("id=\"addform\"", cabs);
        Assert.Contains("id=\"addfolderbtn\"", cabs);
        Assert.Contains("function bindAddFolder", js);
        Assert.Contains("/api/op/games/add", js);
        Assert.Contains("browseFolder(\"path\")", js);
        Assert.Contains("bindAddFolder(", Text("parity.js"));
    }

    [Fact]
    public void My_card_shows_one_click_cards_and_a_hint_and_asks_only_for_the_access_code()
    {
        var html = Text("card.html"); var js = Text("app.js");
        Assert.Contains("id=\"nocards\"", html);
        Assert.Contains("Use the card in ", js);
        Assert.Contains("id=\"cardchange\"", html);
        Assert.Contains("id=\"cardout\"", html);
        Assert.Contains("/api/card/logout", js);
        Assert.Contains("/api/card/choices", js);
        Assert.Contains("No game folder with a card.ini yet", js);
        Assert.Contains("Enter your card's access code.", js);   // [2026-11-19] item 30: access code only
        Assert.DoesNotContain("id=\"chip\"", html);
    }

    [Fact]
    public void Old_server_import_box_has_no_example_path_and_has_Browse_buttons()
    {
        foreach (var p in new[] { "setup.html", "settings.html" })
        {
            var html = Text(p);
            Assert.DoesNotContain("G:\\server", html);
            Assert.Contains("id=\"impbrowse\"", html);
            Assert.Contains("id=\"impbrowsedir\"", html);
            Assert.Contains("Pick a database file…", html);
            Assert.DoesNotContain("Pick a folder instead", html);
            Assert.Matches("<input (?![^>]*placeholder)[^>]*id=\"imppath\"(?![^>]*placeholder)[^>]*>", html);
        }
        var js = Text("app.js");
        // [2026-11-19] Browse shows for every operator (native picker on this PC, in-page browser elsewhere).
        Assert.Contains("$$(\".browse, .browse-old, .browse-any\").forEach(n => n.hidden = !status.operatorAccess)", js);
        Assert.Contains("async function tryNativeBrowse(call)", js);
        Assert.Contains("browseOldServer(\"imppath\", \"folder\")", js);   // Browse… defaults to the folder picker
        Assert.Contains("browseOldServer(\"imppath\", \"file\")", js);     // "Pick a database file…" is the .db dialog
        Assert.Contains("if (await browseOldServer(\"imppath\", \"folder\"))", js);
        Assert.Contains("if (await browseOldServer(\"imppath\", \"file\"))", js);
        Assert.Contains("busy(b, () => browsePath(inp, inp.dataset.browse))", js);
        Assert.Contains("api(\"/api/op/fs/browse\"", js);
        // Don't trust a stale status.folderPicker from page load; always try the native API, fall back on 403 / available:false.
        Assert.DoesNotContain("if (!status?.oldServerPicker) return browseInPage(", js);
        Assert.DoesNotContain("if (!status?.pathPicker) return browseInPage(", js);
    }

    [Fact]
    public void Setup_matchmaking_port_defaults_to_28090_and_game_folder_Browse_uses_the_Game_folders_picker()
    {
        var html = Text("setup.html"); var js = Text("app.js");
        Assert.Contains("id=\"s-matchport\" type=\"number\" min=\"1\" max=\"65535\" value=\"28090\"", html);
        Assert.Contains("joinMatchUrl(val(\"s-match\"), $(\"#s-matchport\") ? $(\"#s-matchport\").value : \"\")", js);
        Assert.Contains("const p = +port || 28090", js);
        // Step 1 and the Game folders page share the same picker (browseFolder → /api/op/games/browse), shown on loopback.
        Assert.Contains("<button type=\"button\" class=\"browse\" id=\"qs-browse\">", html);
        Assert.Contains("browseFolder(\"qs-path\")", js);
        Assert.Contains("browseFolder(\"path\")", js);
        Assert.Contains("class=\"browse\"", Text("games.html"));
        Assert.Contains("tryNativeBrowse(() => api(\"/api/op/games/browse\"", js);
        Assert.DoesNotContain("if (!status?.folderPicker) return browseInPage(", js);
    }

    [Fact]
    public void Cabs_seat_cell_does_not_flicker_on_the_5s_poll()
    {
        var js = Text("parity.js");
        var cabs = js[js.IndexOf("pages.cabs = async", StringComparison.Ordinal)..js.IndexOf("window.exvs2ReplayActs = replayActs;", StringComparison.Ordinal)];
        Assert.DoesNotContain("$(\"#cabrows\").replaceChildren(...(data.cabs.length", cabs);   // the old rebuild-everything draw
        Assert.Contains("const rows = new Map();", cabs);                                    // rows keyed by the cab's id
        Assert.Contains("if (!r) { r = makeRow(c); rows.set(key(c), r); }", cabs);           // a row is built once, then updated in place
        Assert.DoesNotContain("r.sig !== sig", cabs);                                        // no row rebuild on a state change
        // [2026-11-19] The seat <select> and its 16 options are made once; polls only relabel / enable options in place.
        Assert.Contains("const makeSeat = (r) =>", cabs);
        Assert.Contains("if (!r.seat) makeSeat(r);", cabs);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cabs, @"r\.seatBox\.replaceChildren\(sel, change, undo\)"));
        Assert.Contains("setText(o, t);", cabs);   // [2026-11-22] compares the English source, so a translated label isn't rewritten every poll
        Assert.Contains("document.activeElement !== sel", cabs);                              // selection never moved while in use
        Assert.DoesNotContain("box.replaceChildren(...seatControls", cabs);                   // the old rebuild on a taken-seat change
        Assert.Contains("if (!r.seat) r.seatBox.replaceChildren(el(\"span\"", cabs);        // a failed poll keeps the last seat
        // State badge and the Play/Stop toggle are updated in place; Stop is red (danger).
        Assert.Contains("if (setText(r.pill, text)) r.pill.className", cabs);
        Assert.Contains("r.toggle.className = on ? \"danger cabtoggle\" : \"cabtoggle\"", cabs);
    }
}
