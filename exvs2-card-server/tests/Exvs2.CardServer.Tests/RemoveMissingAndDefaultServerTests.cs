using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] Remove missing game folders from the list (never delete disk/cards), carry the
/// Client default matchmaking server from an earlier install, and show the "Use this server" hint.</summary>
public class RemoveMissingAndDefaultServerTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
    static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));
    static string Tool(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "tools" }.Concat(p).ToArray()));

    static string Id(JsonNode n) => (n["id"] ?? n["Id"])!.GetValue<string>();
    static string NameOf(JsonNode n) => (n["name"] ?? n["Name"])!.GetValue<string>();

    [Fact]
    public async Task Remove_and_remove_missing_drop_list_entries_and_never_delete_files()
    {
        await using var c = await TestClient.Start();
        var root = Path.Combine(c.Dir, "Games");
        var keepPath = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
        var gonePath = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P5");
        var noExePath = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P6");
        var marker = Path.Combine(noExePath, "keep-me.txt");
        File.WriteAllText(marker, "must stay");
        var keep = await c.Post("api/op/games/add", new { path = keepPath, name = "Cab 1" });
        var gone = await c.Post("api/op/games/add", new { path = gonePath, name = "P5" });
        var noExe = await c.Post("api/op/games/add", new { path = noExePath, name = "P6" });

        Directory.Delete(gonePath, true);
        File.Delete(Path.Combine(noExePath, "vsac29_Release.exe"));
        Assert.False(Directory.Exists(gonePath));
        Assert.True(File.Exists(marker));

        var one = await c.Post("api/op/games/remove", new { id = Id(gone) });
        Assert.True(one["ok"]!.GetValue<bool>());
        Assert.Equal("P5", NameOf(one));
        Assert.False(Directory.Exists(gonePath)); // already gone; Remove must not have recreated it

        var batch = await c.Post("api/op/games/remove-missing", new { });
        Assert.True(batch["ok"]!.GetValue<bool>());
        Assert.Equal(1, batch["count"]!.GetValue<int>());
        var removed = batch["removed"]!.AsArray();
        Assert.Equal("P6", NameOf(removed[0]!));
        Assert.True(Directory.Exists(noExePath));
        Assert.True(File.Exists(marker));
        Assert.Equal("must stay", File.ReadAllText(marker));

        var list = await c.Get("api/op/games");
        var folders = list["folders"]!.AsArray();
        Assert.Contains(folders, f => NameOf(f!) == "Cab 1");
        Assert.DoesNotContain(folders, f => NameOf(f!) is "P5" or "P6");
        Assert.True(Directory.Exists(keepPath));
        Assert.True(File.Exists(Path.Combine(keepPath, "vsac29_Release.exe")));
    }

    [Fact]
    public void Pages_offer_Remove_for_missing_folders_and_never_claim_to_delete_files()
    {
        var app = Asset("app.js");
        var parity = Asset("parity.js");
        var multi = Asset("multicab.js");
        var games = Asset("games.html");
        var cabs = Asset("cabs.html");
        Assert.Contains("/api/op/games/remove", app);
        Assert.Contains("remove-missing", app);
        Assert.Contains("from the Client? Game files are not touched.", app);
        Assert.Contains("Remove this folder from the Client. Game files are not touched.", parity);
        Assert.Contains("removeGameFolder(r.id, r.name)", parity);   // the shared confirm in app.js asks first
        Assert.Contains("No files or cards were deleted.", app);
        Assert.DoesNotContain("r.remove.hidden = !folderMissing(c)", parity);
        foreach (var js in new[] { app, parity, multi })
        {
            Assert.Contains("removeGameFolder", js);
            Assert.Contains("bindRemoveMissing", js);
        }
        // folderMissing still drives "Remove all missing" and missing rows on the main lists.
        // The linked-folders table always offers Remove (list only), so multicab.js no longer gates it on folderMissing.
        // parity.js marks a missing row itself (c.exists === false) and leaves "Remove all missing" to bindRemoveMissing.
        Assert.Contains("folderMissing", app);
        Assert.Contains("c.exists === false", parity);
        Assert.Contains("id=\"rmmissing\"", games);
        Assert.Contains("id=\"rmmissing\"", cabs);
        Assert.Contains("Remove all missing", games);
        Assert.Contains("Remove all missing", cabs);
        Assert.Contains("Cards on the card server are never deleted, and no files are deleted.", games);
        Assert.Contains("Cards on the card server are never deleted, and no files are deleted.", cabs);
    }

    [Fact]
    public async Task Default_choice_and_rooms_use_the_Use_this_server_hint_when_no_match_url_is_set()
    {
        await using var c = await TestClient.Start();
        Assert.True(MatchmakingCarryover.IsEmptyOrStarterUrl(c.Rt.Config.Config.Matchmaking.MatchUrl));
        var games = await c.Get("api/op/games");
        var def = games["matchDefault"]!;
        Assert.False(def["set"]!.GetValue<bool>());
        Assert.Equal("not set", def["label"]!.GetValue<string>());
        Assert.Equal(MatchmakingCarryover.NoDefaultServer, def["hint"]!.GetValue<string>());
        var path = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path, name = "Cab 1" });
        var after = (await c.Get("api/op/games")).ToJsonString();
        Assert.Contains("No default server chosen", after);
        Assert.DoesNotContain("Client default (not set)", after);
        Assert.DoesNotContain("Client default (local)", after);
        var cabs = (await c.Get("api/op/cabs")).ToJsonString();
        Assert.Contains("No default server chosen", cabs);
        Assert.DoesNotContain("Client default (not set)", cabs);
        Assert.DoesNotContain("Client default (local)", cabs);

        var card = FakeCard.Make(33);
        using var f = new LegacyFixture();
        f.AddCard(card, "ROOMER", 2, 1, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        await c.Post("api/card/login", new { accessCode = card.AccessCode });
        var rooms = await c.Get("api/card/rooms");
        Assert.False(rooms["configured"]!.GetValue<bool>());
        Assert.Equal(MatchmakingCarryover.NoDefaultServer, rooms["message"]!.GetValue<string>());

        var create = await c.PostRaw("api/card/rooms/create", new { name = "Nice Nature" });
        Assert.Equal(503, (int)create.StatusCode);
        var body = await create.Content.ReadAsStringAsync();
        Assert.Contains("no_registry", body);
        Assert.Contains(MatchmakingCarryover.NoDefaultServer, body);
    }

    [Fact]
    public void Home_shows_the_hint_and_rebuilds_cab_rows_when_folders_change()
    {
        // [2026-12-01] the desktop window is gone; Home shows the same hint and rebuilds its rows when the folders change
        var shell = Src("Exvs2.CardServer", "Web", "ClientShell.cs");
        Assert.Contains("MatchmakingCarryover.NoDefaultServer", shell);
        Assert.Contains("IsEmptyOrStarterUrl", shell);
        var js = Src("Exvs2.CardServer", "Web", "wwwroot", "home.js");
        Assert.Contains("if (body.dataset.ids !== ids) {", js);
        Assert.Contains("NotifyChanged", Src("Exvs2.CardServer", "Web", "ClientRuntime.cs"));
    }

    [Fact]
    public void Copy_data_script_carries_matchmaking_when_the_new_install_is_starter()
    {
        var cmd = Tool("release", "copy-data-from-previous.cmd");
        var ps = Tool("release", "copy-matchmaking-from-previous.ps1");
        Assert.Contains("copy-matchmaking-from-previous.ps1", cmd);
        Assert.Contains("Checking matchmaking in cardserver.json", cmd);
        Assert.Contains("Carried over the matchmaking server", ps);
        Assert.Contains("This build already has a matchmaking address", ps);
        Assert.DoesNotContain("tagSecret", cmd);
        Assert.Contains("tagSecret", ps); // skipped keys only
        Assert.Contains("$skip", ps);
    }

    /// <summary>[2026-11-24] A build ships a starter cardserver.json, so "copy only when missing" never carried the
    /// user's real one over. The earlier file now replaces the starter, which is kept as a backup first.</summary>
    [Fact]
    public void Copy_data_script_copies_the_earlier_cardserver_json_over_the_starter_and_backs_it_up()
    {
        var cmd = Tool("release", "copy-data-from-previous.cmd");
        Assert.DoesNotContain("if not exist \"%HERE%\\cardserver.json\" if exist \"%OLD%\\cardserver.json\" copy", cmd);
        var backup = cmd.IndexOf("copy /y \"%HERE%\\cardserver.json\" \"%BAK%\"", StringComparison.Ordinal);
        var copy = cmd.IndexOf("copy /y \"%OLD%\\cardserver.json\" \"%HERE%\\cardserver.json\"", StringComparison.Ordinal);
        Assert.True(backup > 0, "starter backed up");
        Assert.True(copy > backup, "earlier file copied after the backup");
        Assert.Contains("cardserver.starter.json", cmd);
        Assert.Contains("cardserver.starter-%%T.json", cmd);   // an older backup is never overwritten
        Assert.Contains("goto nojson)", cmd);                  // a failed backup leaves the starter alone
        Assert.True(cmd.IndexOf(":nojson", StringComparison.Ordinal) < cmd.IndexOf("copy-matchmaking-from-previous.ps1\" -Here", StringComparison.Ordinal));
    }

    /// <summary>[2026-11-24] The database writes to cardserver.db-wal, so cardserver.db's own time can be hours old and
    /// several builds can tie on it. The picker uses the newer of the two, so it finds the build that was really used last.</summary>
    [Fact]
    public void Copy_data_script_picks_the_earlier_build_by_the_newest_of_db_and_wal()
    {
        var cmd = Tool("release", "copy-data-from-previous.cmd");
        Assert.Contains("'cardserver.db','cardserver.db-wal'", cmd);
        Assert.DoesNotContain("Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName 'data\\cardserver.db')).LastWriteTime }", cmd);
    }

    [Fact]
    public void Carryover_merges_matchmaking_from_an_earlier_file_and_never_copies_secrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-carry-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        var destDir = Path.Combine(dir, "new");
        var srcDir = Path.Combine(dir, "old");
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(srcDir);
        try
        {
            File.WriteAllText(Path.Combine(destDir, "cardserver.json"), """
                {
                  // starter
                  "listen": { "game": "http://127.0.0.1:28080", "extraGame": [ "http://127.0.0.1:28081" ] },
                  "matchmaking": { "matchUrl": "", "label": "local", "tagSecret": "dest-secret" }
                }
                """);
            File.WriteAllText(Path.Combine(srcDir, "cardserver.json"), """
                {
                  "listen": { "game": "http://127.0.0.1:1" },
                  "matchmaking": { "matchUrl": "http://203.0.113.10:28090/match", "label": "Server West", "tagSecret": "src-secret" }
                }
                """);
            var r = MatchmakingCarryover.ApplyFile(Path.Combine(destDir, "cardserver.json"), Path.Combine(srcDir, "cardserver.json"));
            Assert.Contains("Carried over the matchmaking server (Server West)", r);
            Assert.DoesNotContain("203.0.113", r);
            Assert.DoesNotContain("src-secret", r);
            Assert.DoesNotContain("dest-secret", r);
            var text = File.ReadAllText(Path.Combine(destDir, "cardserver.json"));
            Assert.Contains("http://203.0.113.10:28090/match", text);
            Assert.Contains("Server West", text);
            Assert.Contains("28081", text); // dest listen/extraGame kept
            Assert.DoesNotContain("src-secret", text);
            // Leave dest's secret alone (or omit it) — never overwrite with the earlier secret.
            Assert.DoesNotContain("\"tagSecret\": \"src-secret\"", text);

            // Second run: dest now has a URL, so leave it.
            var again = MatchmakingCarryover.ApplyFile(Path.Combine(destDir, "cardserver.json"), Path.Combine(srcDir, "cardserver.json"));
            Assert.Contains("already has a matchmaking address", again);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Sign_out_is_delegated_in_app_js_and_every_sidebar_page_loads_it()
    {
        var app = Asset("app.js");
        Assert.Contains("async function cardSignOut()", app);
        Assert.Contains("/api/card/logout", app);
        Assert.Contains("document.addEventListener(\"click\"", app);
        Assert.Contains("#side-out, #cardout", app);
        Assert.Contains("Couldn't sign out.", app);
        Assert.Contains("id: \"side-out\"", app);
        Assert.Contains("window.exvs2AfterCardSignOut", app);
        Assert.DoesNotContain("window.exvs2CardSignOut = signOut", app);

        var www = Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "wwwroot");
        var pages = Directory.GetFiles(www, "*.html")
            .Where(p => File.ReadAllText(p).Contains("<aside", StringComparison.OrdinalIgnoreCase)
                        && File.ReadAllText(p).Contains("class=\"side\"", StringComparison.Ordinal))
            .ToList();
        Assert.True(pages.Count >= 8, "expected every main UI page to have a sidebar");
        foreach (var page in pages)
        {
            var html = File.ReadAllText(page);
            Assert.True(html.Contains("app.js", StringComparison.Ordinal),
                Path.GetFileName(page) + " has a sidebar but does not load app.js, so Sign out would not be wired");
        }
    }

    [Fact]
    public void Locales_share_the_Use_this_server_hint()
    {
        var en = Asset("i18n.en.json");
        Assert.Contains(MatchmakingCarryover.NoDefaultServer, en);
        foreach (var loc in new[] { "en.json", "ja.json", "zh-Hant.json", "zh-Hans.json", "ko.json", "es.json", "pt.json" })
        {
            var t = Asset("i18n." + loc);
            Assert.Contains("rooms.this_client_s_matchmaker_has", t);
            Assert.Contains("extra.mm_not_set", t);
            Assert.Contains("cardedit.no_matchmaking_server_set", t);
            Assert.Contains("server.this_client_has_no_matchmaker", t);
            // es / pt name the buttons as they are translated in their own UI ("Servidores" / "Usar este servidor").
            Assert.Contains(loc is "es.json" or "pt.json" ? "Servidores" : "Servers", t);
            Assert.Contains(loc is "es.json" or "pt.json" ? "Usar este servidor" : "Use this server", t);
        }
    }
}
