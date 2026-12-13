using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] Cab rows grid, self-ended cabs aren't crashes, native tab raise, Stats Combat tab, Match history
/// filters, wider summary, sidebar, leaderboards layout, inline Event mode, no built-in servers, no Discord id box.</summary>
public class BatchFixes1045Tests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));

    [Fact]
    public void Home_cab_rows_are_one_table_with_fixed_columns_and_a_capped_name()
    {
        // [2026-12-01] the cab rows moved from the Client window to Home
        var js = Src("Exvs2.CardServer", "Web", "wwwroot", "home.js");
        var css = Src("Exvs2.CardServer", "Web", "wwwroot", "home.css");
        // [2026-12-02 item 18] the actions share one wrapping cell so every button stays visible
        // [2026-12-05] the name cell also holds the plain card line under the name
        // [2026-12-07] and the SHA-256 list for a file that failed the check
        // [2026-12-13 Home facelift] one compact row: Play/Stop, Settings and a ··· menu (seat, Undo, auto-tap) in the actions cell
        Assert.Contains("const tr = el(\"tr\", {}, el(\"td\", { class: \"wp\" }, launch), nameCell, el(\"td\", { class: \"acts\" }, toggle, settings, more));", js);
        Assert.Contains("const menu = el(\"div\", { class: \"h-menu\" }, seatLab, change, undo, autoLab);", js);
        Assert.Contains("el(\"div\", { class: \"h-meta\" }, state, seatTxt), cardLine, hashBox, readerActs, portLine);", js);
        Assert.Contains(".home .h-cabs-wrap{overflow-x:visible}", css);
        Assert.Contains("setText(r.name, c.title); r.name.title = c.title;", js);
        Assert.Contains(".home .h-cabs td.nm{max-width:260px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap", css);
        Assert.Contains("id=\"h-cabs\"", Src("Exvs2.CardServer", "Web", "wwwroot", "home.html"));
    }

    private sealed class FakeProbe : IProcessProbe
    {
        public List<WatchedProc> Procs { get; } = new();
        public Dictionary<int, int?> Codes { get; } = new();
        public Dictionary<int, uint?> Crash { get; } = new();
        public int Lookups;
        public IEnumerable<WatchedProc> Running(string exeName) => Procs.Where(p => Path.GetFileName(p.Path).Equals(exeName, StringComparison.OrdinalIgnoreCase)).ToList();
        public void Track(int pid) { }
        public int? ExitCode(int pid) => Codes.GetValueOrDefault(pid);
        public Task<uint?> CrashCodeAsync(int pid, string exePath, DateTime exitedUtc, CancellationToken ct) { Lookups++; return Task.FromResult(Crash.GetValueOrDefault(pid)); }
    }

    [Fact]
    public async Task A_cab_the_Client_ended_is_info_not_a_crash_but_a_real_crash_still_is()
    {
        var folders = new List<GameFolderEntry> { new() { Name = "Cab 3", Path = "/games/EXVS2IB_V29_P3" } };
        var feed = new LogFeed(); var probe = new FakeProbe();
        var w = new CabWatch(() => folders, feed, probe, () => DateTime.UtcNow, TimeZoneInfo.Utc, g => g.Name + " (Server B)");
        const int ended = 914001, asked = 914002, crashed = 914003;
        foreach (var pid in new[] { ended, asked, crashed }) probe.Procs.Add(new(pid, "/games/EXVS2IB_V29_P3/vsac29_Release.exe"));
        await w.TickAsync();
        ClientEnded.Asked(ended); ClientEnded.Ending(ended);     // didn't close in 5 s: the Client ended it
        ClientEnded.Asked(asked);                              // closed when asked
        probe.Procs.Clear();
        probe.Codes[ended] = -1; probe.Codes[asked] = 0; probe.Codes[crashed] = unchecked((int)0xC0000005);
        await w.TickAsync();
        var lines = feed.Since(0);
        var e = Assert.Single(lines, l => l.Text.Contains("ended by the Client"));
        Assert.Equal("info", e.Level);
        Assert.StartsWith("Cab 3 (Server B) (EXVS2IB_V29_P3) was ended by the Client at", e.Text);
        Assert.DoesNotContain("0xFFFFFFFF", e.Text);
        Assert.Equal("info", Assert.Single(lines, l => l.Text.Contains("was closed by the Client")).Level);
        var c = Assert.Single(lines, l => l.Text.Contains("crashed"));
        Assert.Equal("error", c.Level);
        Assert.Equal(1, probe.Lookups);   // only the real crash got an Application Error lookup
    }

    [Fact]
    public void Client_ended_marks_expire_and_can_be_forgotten()
    {
        ClientEnded.Ending(914101);
        Assert.Null(ClientEnded.Take(914101, DateTime.UtcNow + ClientEnded.Keep + TimeSpan.FromSeconds(1)));
        ClientEnded.Asked(914102); ClientEnded.Forget(914102);
        Assert.Null(ClientEnded.Take(914102));
        ClientEnded.Ending(914103); ClientEnded.Asked(914103);   // asking again never downgrades an end
        Assert.Equal(ClientEnded.How.Ended, ClientEnded.Take(914103));
    }

    [Fact]
    public void Seat_restart_marks_its_own_stops_and_log_lines_use_the_shown_cab_name()
    {
        var sr = Src("Exvs2.CardServer", "Web", "SeatRestart.cs");
        Assert.Contains("ClientEnded.Asked(pid)", sr);
        Assert.Contains("ClientEnded.Ending(pid)", sr);
        Assert.Contains("var shown = _rt.CabName(name);", sr);
        Assert.Contains("_rt.Log.Warn(\"cabs\", $\"{shown}: {s}\")", sr);
        Assert.Contains("ClientEnded.Asked(pid)", Src("Exvs2.CardServer.Local", "Parity", "CabProcessControl.cs"));
        Assert.Contains("display: g => ClientCardSwitch.CabDisplayName(rt, g.Id, g.Name)", Src("Exvs2.CardServer", "Web", "ClientParity.cs"));
    }

    [Theory]
    [InlineData("\u27e6EXVS2 a1b2c3d4\u27e7 Cabs · EXVS2 Client — Zen Browser", "a1b2c3d4", 2)]
    [InlineData("\u27e6EXVS2 a1b2c3d4\u27e7 Status · EXVS2 Client - Chromium", "a1b2c3d4", 2)]
    [InlineData("Cabs · EXVS2 Client — Zen Browser", "a1b2c3d4", null)]
    [InlineData("\u27e6EXVS2 ffff0000\u27e7 Cabs · EXVS2 Client", "a1b2c3d4", null)]
    public void Window_pick_finds_the_marked_browser_window(string title, string marker, int? want)
    {
        var wins = new List<(int, string)> { (1, "EXVS2 Client 0.0.1-proto"), (2, title), (3, "Notepad") };
        Assert.Equal(want, WindowPick.ByMarker(wins, marker));
    }

    [Fact]
    public void Window_pick_fallback_needs_exactly_one_web_ui_window_and_rejects_bad_markers()
    {
        Assert.Equal(2, WindowPick.ByWebTitle(new List<(int, string)> { (1, "EXVS2 Client 0.0.1"), (2, "Stats · EXVS2 Client — Zen Browser") }));
        Assert.Null(WindowPick.ByWebTitle(new List<(int, string)> { (2, "Stats · EXVS2 Client - Chromium"), (3, "Cabs · EXVS2 Client — Zen") }));
        Assert.Null(WindowPick.ByWebTitle(new List<(int, string)> { (1, "EXVS2 Client 0.0.1") }));
        Assert.False(WindowPick.ValidMarker("A1B2"));
        Assert.False(WindowPick.ValidMarker("<script>"));
        Assert.True(WindowPick.ValidMarker(TabHub.NewMarker()));
    }

    [Fact]
    public async Task Focus_requests_carry_a_marker_and_raise_after_the_tab_acks()
    {
        var h = new TabHub(); var raised = new List<string>();
        h.Raise = m => { lock (raised) raised.Add(m); return Task.CompletedTask; };
        var t = h.Add("ui");
        var focus = h.FocusExisting("/cabs");
        Assert.True(await t.Out.Reader.WaitToReadAsync());
        Assert.True(t.Out.Reader.TryRead(out var msg));
        Assert.Contains("\"marker\":\"" + h.LastMarker + "\"", msg);
        var nonce = System.Text.RegularExpressions.Regex.Match(msg!, "\"nonce\":\"([0-9a-f]+)\"").Groups[1].Value;
        Assert.True(h.Ack(nonce));
        Assert.True(await focus);
        Assert.Equal(new[] { h.LastMarker }, raised);

        var r1 = h.Add("room");
        Assert.Equal(1, h.NewRoom());
        Assert.True(r1.Out.Reader.TryRead(out var room));
        Assert.Contains("\"marker\":\"" + h.LastMarker + "\"", room);
        var js = Asset("app.js");
        Assert.Contains("const MARK_MS = 3500;", js);
        Assert.Contains("markTitle(marker);\n    await post(\"ack\"", js);          // marker before the ack
        Assert.Contains("document.title = bare(document.title)", js);           // title put back
        Assert.Contains("Runtime.Tabs.Raise = WebWindowRaise.RaiseAsync", Src("Exvs2.Client", "Program.cs"));
        var raise = Src("Exvs2.Client", "WebWindowRaise.cs");
        Assert.Contains("AttachThreadInput", raise); Assert.Contains("SW_RESTORE", raise); Assert.Contains("AllowSetForegroundWindow", raise);
    }

    [Fact]
    public void Sidebar_has_no_change_card_and_is_one_sticky_scrolling_column()
    {
        var js = Asset("app.js"); var css = Asset("app.css");
        var acct = js[js.IndexOf("function renderAccount()", StringComparison.Ordinal)..];
        acct = acct[..acct.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.DoesNotContain("Change card", acct);
        Assert.Contains("Sign out", acct);
        Assert.Contains("id=\"cardchange\"", Asset("card.html"));   // still on My card
        // [2026-11-23] Looks: the sidebar column runs the page's height; its contents (.side-in) are the one sticky, scrolling column
        Assert.Contains(".side{flex:none;width:var(--side-w);align-self:stretch;position:relative;", css);
        Assert.Contains(".side-in{position:sticky;top:0;max-height:100vh;overflow-y:auto;display:flex;flex-direction:column", css);
        Assert.Contains(".sidenav{flex:none;display:flex;flex-direction:column;flex-wrap:nowrap;align-items:stretch;", css);
        Assert.Contains("($(\".side-in\", aside) || aside).append(box)", acct);
    }

    [Fact]
    public void Profile_is_the_first_and_default_stats_tab_and_match_history_is_history_only()
    {
        var html = Asset("stats.html"); var js = Asset("stats.js"); var play = Asset("cardplay.js");
        var tabs = html[html.IndexOf("id=\"stattabs\"", StringComparison.Ordinal)..];
        Assert.True(tabs.IndexOf("data-tab=\"combat\"", StringComparison.Ordinal) < tabs.IndexOf("data-tab=\"suits\"", StringComparison.Ordinal));
        // [2026-12-13 profile tab] Profile is first and the default now; Combat is second
        Assert.True(tabs.IndexOf("data-tab=\"profile\"", StringComparison.Ordinal) < tabs.IndexOf("data-tab=\"combat\"", StringComparison.Ordinal));
        Assert.Contains("class=\"tab on\" role=\"tab\" data-tab=\"profile\">Profile", html);
        Assert.Contains("id=\"combatcard\"", html);
        Assert.Contains("/cardplay.js", html);
        Assert.Contains("const ids = [\"profile\", \"combat\", \"suits\", \"level\", \"class\"];", js);
        Assert.Contains("window.exvs2FillCombatStats?.(body, data)", js);
        Assert.Contains("/api/card/history/cards", js);
        Assert.Contains("window.exvs2FillCombatStats = (host, data)", play);
        var hist = play[play.IndexOf("window.exvs2FillMatchHistory = (host, data)", StringComparison.Ordinal)..];
        hist = hist[..hist.IndexOf("\n};", StringComparison.Ordinal)];
        Assert.DoesNotContain("combat-stats", hist);
        var h = Asset("history.html");
        Assert.DoesNotContain("for battle stats and", h);
        Assert.Contains("href=\"/stats#combat\"", h);
    }

    [Fact]
    public void Match_history_reuses_the_replays_filters_and_search()
    {
        var mf = Asset("matchfilter.js");
        Assert.Contains("window.exvs2MatchFilter = { norm, dayKey, inDates, matchPlayers, matchTeams, displayName, takenNames, suggestForBox, suggestBox, stageModeBar, suitPicker, dateBar, searchLines, teamSearch, choices, playerPicker }", mf);
        Assert.Contains("/matchfilter.js", Asset("history.html"));
        Assert.Contains("/matchfilter.js", Asset("replays.html"));
        Assert.Contains("MF.matchTeams(", Asset("replays.js"));
        Assert.Contains("MF.dateBar(", Asset("replays.js"));
        Assert.Contains("MF.teamSearch(", Asset("replays.js"));
        var h = Asset("history.js");
        Assert.Contains("MF.teamSearch(search, lists.you, lists.opponent1, redraw", h);
        Assert.Contains("MF.dateBar(filt, fetchNow", h);
        Assert.Contains("put(\"you\", search.you)", h);
        Assert.Contains("put(\"opponent1\", search.opponent1)", h);
        Assert.Contains("id=\"histfilter\"", Asset("history.html"));
        Assert.DoesNotContain("const used = new Set();", Asset("replays.js"));   // the greedy matcher is gone
        Assert.Contains("if (go(i + 1)) return true;", mf);                      // backtracking
    }

    [Fact]
    public void Post_match_summary_is_wide_compact_and_scrolls_only_as_a_fallback()
    {
        var css = Asset("parity.css"); var js = Asset("app.js");
        Assert.Contains(".netdlg { max-width: min(1680px, 96vw); width: min(1680px, 96vw);", css);
        Assert.Contains(".netsum .tbl th, .netsum .tbl td { padding: 4px 5px; white-space: nowrap; }", css);
        Assert.Contains(".netsum .tbl td.rating { white-space: normal;", css);
        Assert.Contains(".netsum .tbl td.notes { white-space: normal;", css);
        Assert.Contains("@media (max-width:1399px)", css);
        Assert.DoesNotContain(".battlesum table { overflow-x: auto; display: block; }", css);
        Assert.Contains("el(\"div\", { class: \"battlesum\" }, el(\"div\", { class: \"scrollx\" }", js);
        Assert.Contains("class: \"ratechg\"", js);
    }

    [Fact]
    public void Leaderboard_tables_never_overlap_and_community_tables_scroll_in_their_column()
    {
        var html = Asset("leaderboard.html");
        Assert.Contains("<div class=\"lb-wide\"><h4>Player level</h4>", html);
        Assert.Contains("<div><h4>Class rate (team)</h4><div class=\"scrollx\">", html);
        // [2026-11-28] the community boards are rows (large 1-10, compact 11+), not a table: they wrap in their own column
        Assert.Contains("class: \"lbx-list\"", Asset("leaderboard.js"));
        Assert.Contains("@media (max-width:799px){.lbx-head{display:none}", Asset("app.css"));
    }

    [Fact]
    public void About_translations_is_always_shown_with_the_notice()
    {
        var html = Asset("settings.html");
        Assert.Contains("<div class=\"i18n-about\"><h3 data-i18n=\"i18n.mt.about\">About translations</h3><p class=\"muted\" data-i18n=\"i18n.mt.about_body\"></p></div>", html);
        Assert.DoesNotContain("<details class=\"i18n-about\">", html);
    }

    [Fact]
    public void Event_mode_is_inline_in_settings_and_the_old_page_redirects()
    {
        var html = Asset("settings.html");
        var sec = html[html.IndexOf("id=\"eventlink\"", StringComparison.Ordinal)..];
        sec = sec[..sec.IndexOf("</section>", StringComparison.Ordinal)];
        foreach (var id in new[] { "evtoday", "evon", "evmode", "evfixed", "evtimer", "evrows", "evsave" }) Assert.Contains($"id=\"{id}\"", sec);
        Assert.Contains("Cabs pick up a change the next time they start.", sec);
        Assert.DoesNotContain("Open Event mode settings", html);
        Assert.Contains("/event.js", html);
        Assert.Contains("window.exvs2EventSettings?.()", Asset("app.js"));
        Assert.Contains("Results.Redirect(\"/settings/event\")", Src("Exvs2.CardServer", "Web", "EventWeb.cs"));
    }

    [Fact]
    public async Task Old_event_url_redirects_to_settings()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        using var noFollow = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        var r = await noFollow.GetAsync("event");
        Assert.Equal("/settings/event", r.Headers.Location?.OriginalString);
    }

    [Fact]
    public void No_discord_application_id_box_and_the_built_in_id_is_always_used()
    {
        Assert.DoesNotContain("discordid", Asset("settings.html"));
        Assert.DoesNotContain("discordid", Asset("app.js"));
        Assert.DoesNotContain("Leave the Application ID blank", Asset("app.js"));
        Assert.Contains("var appId = DiscordPresence.DefaultAppId;", Src("Exvs2.CardServer", "Web", "ClientRuntime.cs"));
    }

    [Fact]
    public void No_built_in_servers_addresses_or_places_in_the_client()
    {
        var bad = new System.Text.RegularExpressions.Regex(@"198\.51\.100\.1[123]|\bExample City\b");
        var hits = new List<string>();
        foreach (var dir in new[] { "Exvs2.Client", "Exvs2.CardServer", "Exvs2.CardServer.Core", "Exvs2.CardServer.Local" })
            foreach (var f in Directory.EnumerateFiles(Path.Combine(Root(), "src", dir), "*", SearchOption.AllDirectories))
            {
                if (f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") || f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                if (!(f.EndsWith(".cs") || f.EndsWith(".js") || f.EndsWith(".html") || f.EndsWith(".json") || f.EndsWith(".css"))) continue;
                if (f.EndsWith("RegionCodes.cs")) continue;   // player regions / time zones, not servers
                if (bad.IsMatch(File.ReadAllText(f))) hits.Add(Path.GetFileName(f));
            }
        Assert.Empty(hits);
        Assert.Contains("const DEFAULT_MASTER = \"\";", Asset("app.js"));
        Assert.Null(CabMatchBook.LinkWarning(new (string, string?)[] { ("Server A", "http://203.0.113.10:28090/match"), ("again", "203.0.113.10:28090") }));
        Assert.Equal("Cabs here use more than one matchmaking server: Server A, Server B. Cabs on different servers only match each other if those servers are linked.",
            CabMatchBook.LinkWarning(new (string, string?)[] { ("Server A", "http://203.0.113.10:28090/match"), ("Server B", "203.0.113.11:28090") }));
        var js = Asset("app.js");
        Assert.Contains("Port ${st.gamePort ?? 28080} uses ${st.baseServer || st.matchLabel || \"the active server\"}", js);
        Assert.Contains("Port ${r.port} uses ${r.server}", js);
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: the 2026-12-13 Cabs facelift dropped the cab table and the Game folders tab")]
    public void Cabs_game_folders_table_has_balanced_fixed_columns_and_one_line_cells()
    {
        var html = Asset("cabs.html"); var css = Asset("app.css"); var js = Asset("parity.js");
        Assert.Contains("<table class=\"tbl cabfolders\"><colgroup><col class=\"c-pick\"><col class=\"c-nolm\">", html);
        Assert.Contains(".tbl.cabfolders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("body[data-page=cabs] main{max-width:min(1680px,100%);width:100%;min-width:0;box-sizing:border-box}", css);
        Assert.DoesNotContain("body[data-page=cabs] main{max-width:min(1320px,100%)}", css);
        Assert.Contains(".cabfolders th,.cabfolders td{vertical-align:middle;padding:6px 6px}", css);
        Assert.Contains("el(\"div\", { class: \"cabstate\" }, r.pill, r.toggle)", js);
        Assert.Contains("r.seatBox = el(\"div\", { class: \"seatbox\" });", js);
        Assert.Contains("r.path.title = c.path;", js);
        Assert.Contains("emptyRow(9, \"No game folders yet. Press Add folder.\")", js);
        Assert.Contains("button.runpick", css);
        Assert.Contains(".cabfolders col.c-run{width:108px}", css);
    }

    [Fact]
    public void Picture_import_example_is_a_generic_server_infinite_folder()
    {
        // Settings still shows wwwroot; Setup lets you pick the Server Infinite folder itself (wwwroot is found automatically).
        var settings = Asset("settings.html");
        var setup = Asset("setup.html");
        Assert.Contains("placeholder=\"e.g. C:\\...\\Server-Infinite-v1.2.0\\wwwroot\"", settings);
        Assert.Contains("placeholder=\"e.g. C:\\...\\Server-Infinite-v1.2.0\"", setup);
        foreach (var html in new[] { settings, setup })
        {
            Assert.Contains("Server-Infinite-v1.2.0", html);
            Assert.DoesNotContain("placeholder=\"e.g. E:\\Games\\EXVS2IB_V29\\_re\\mm-server\"", html);
        }
    }
}
