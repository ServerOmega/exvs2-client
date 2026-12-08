using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-20] Importing from an upstream Server-Infinite 1.2.0 folder (EXVS2-IB-Server layout: ServerInfinite.db +
/// Configurations\server.json with only CardServerConfig), the preview's card list / cab-card check with masked codes,
/// and the "when you can import" checklist. All data here is synthetic (FAKE codes).
/// </summary>
public sealed class ImportRequirementsTests : IDisposable
{
    private readonly List<string> _dirs = new();
    public void Dispose() { SqliteConnection.ClearAllPools(); foreach (var d in _dirs) try { Directory.Delete(d, true); } catch { } }

    private string Temp(string tag) { var d = Path.Combine(Path.GetTempPath(), "exvs2-impreq-" + tag + "-" + Guid.NewGuid().ToString("n")[..8]); Directory.CreateDirectory(d); _dirs.Add(d); return d; }

    private static string UpstreamSchema()
    {
        using var s = typeof(ImportRequirementsTests).Assembly.GetManifestResourceStream("server-infinite-1.2.0-upstream.sql")!;
        return new StreamReader(s).ReadToEnd();
    }

    private static SqliteConnection Open(string db) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()); c.Open(); return c; }
    private static void Exec(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    /// <summary>A row with every NOT NULL column filled (0 / ''), plus the given values.</summary>
    private static long Insert(SqliteConnection c, string table, Dictionary<string, object> values)
    {
        var cols = new List<(string Name, string Type, bool NotNull, bool Pk)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
            using var r = cmd.ExecuteReader();
            while (r.Read()) cols.Add((r.GetString(1), r.GetString(2), r.GetInt32(3) == 1, r.GetInt32(5) > 0));
        }
        Assert.NotEmpty(cols);
        var use = cols.Where(x => values.ContainsKey(x.Name) || (x.NotNull && !x.Pk)).ToList();
        using var ins = c.CreateCommand();
        ins.CommandText = $"INSERT INTO \"{table}\"({string.Join(",", use.Select(x => "\"" + x.Name + "\""))}) VALUES({string.Join(",", use.Select((_, i) => "$p" + i))}); SELECT last_insert_rowid();";
        for (int i = 0; i < use.Count; i++)
            ins.Parameters.AddWithValue("$p" + i, values.TryGetValue(use[i].Name, out var v) ? v : use[i].Type.Contains("TEXT", StringComparison.OrdinalIgnoreCase) ? "" : 0);
        return (long)ins.ExecuteScalar()!;
    }

    /// <summary>An upstream EXVS2-IB-Server folder: ServerInfinite.db from its schema, Configurations\server.json without OnlineTag.</summary>
    private string UpstreamFolder(string parent, string name, bool withHistory, params (string Name, FakeCard Card)[] cards)
    {
        var dir = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        File.WriteAllText(Path.Combine(dir, "Configurations", "server.json"), "{ \"CardServerConfig\": { \"AutoUpgradeDatabase\": true } }");
        File.WriteAllText(Path.Combine(dir, "Configurations", "kestrel.json"), "{ }");
        var db = Path.Combine(dir, "ServerInfinite.db");
        using var c = Open(db);
        Exec(c, UpstreamSchema());
        if (withHistory)
        {
            Exec(c, "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" TEXT NOT NULL PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL)");
            Exec(c, "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20260530083847_PublishedDatabaseBaseline','9.0.0'),('20261031010000_UpgradeToVersion120','9.0.0')");
        }
        foreach (var (n, card) in cards)
        {
            var id = Insert(c, "exvs2ob_card_profile", new() { ["UserName"] = n, ["Gp"] = 1234, ["AccessCode"] = card.AccessCode, ["ChipId"] = card.ChipId, ["SessionId"] = "FAKESESSION",
                ["UploadToken"] = "FAKEUPLOADTOKEN", ["UploadTokenExpiry"] = "2026-01-01", ["LastLoginCabinet"] = "FAKEPCB99999", ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
            Insert(c, "exvs2ob_battle_win_loss_record", new() { ["CardId"] = id, ["TotalWin"] = 7, ["TotalLose"] = 3 });
            Insert(c, "exvs2ob_battle_player_level", new() { ["CardId"] = id, ["PlayerLevelId"] = 5 });
            Insert(c, "exvs2ob_battle_solo_class_record", new() { ["CardId"] = id, ["ClassId"] = 3, ["Rate"] = 1500.0 });
            Insert(c, "exvs2ob_tag_team_data", new() { ["CardId"] = id, ["TeamName"] = "UPSTREAM TEAM" });
        }
        return dir;
    }

    private static (CardStore Store, OldDbImport Imp) NewServer(string dir)
    {
        var db = new Database(Path.Combine(dir, "data", Database.FileName));
        db.Migrate();
        var store = new CardStore(db);
        return (store, new OldDbImport(store, Path.Combine(dir, "data", "backups"), (_, _) => { }));
    }

    [Fact]
    public void Upstream_ServerInfinite_120_folder_previews_with_ServerId_0_and_imports()
    {
        var root = Temp("up");
        var a = FakeCard.Make(7101); var b = FakeCard.Make(7102);
        var folder = UpstreamFolder(root, "EXVS2-IB-Server", withHistory: true, ("UPALPHA", a), ("UPBETA", b));
        var before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(p => p, p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))));
        var (store, imp) = NewServer(Temp("srv"));

        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal("old-server", p.Kind);
        Assert.Equal(0, p.ServerId);
        Assert.Contains("upstream", p.ServerIdFrom);
        Assert.Equal("Server-Infinite 1.2.0 (EXVS2-IB-Server)", p.Format);
        Assert.Equal((2L, 2), (p.Cards, p.Import));
        Assert.True(p.ParityOk);
        Assert.Equal(new[] { ("UPALPHA", "…" + a.AccessCode[^4..]), ("UPBETA", "…" + b.AccessCode[^4..]) }, p.CardList.Select(c => (c.Name, c.Code)).ToArray());
        var json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain(a.AccessCode, json); Assert.DoesNotContain(b.AccessCode, json); Assert.DoesNotContain(a.ChipId, json);
        Assert.DoesNotContain("CodeHashes", json);

        var r = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal(2, r.Import);
        Assert.Equal(2, store.CardCount());
        Assert.Single(store.FindByAccessCode(a.AccessCode));
        Assert.Single(store.FindByAccessCode(" " + b.AccessCode.ToLowerInvariant() + " "));
        // pilot id = card number (ServerId 0), like the upstream server sent it
        Assert.True(r.OriginalUnchanged);
        foreach (var (path, hash) in before) Assert.Equal(hash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        Assert.Equal(before.Keys.OrderBy(x => x), Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(x => x));

        // Again: duplicates are skipped.
        var again = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal((0, 2), (again.Import, again.AlreadyHere));
    }

    [Fact]
    public void Server_Infinite_113_database_is_recognized_and_keeps_every_route_battle_difficulty()
    {
        // [2026-12-08] The 1.13 line has its own migration names. Synthetic rows only; read by column name.
        var root = Temp("m113");
        var card = FakeCard.Make(7301);
        var folder = UpstreamFolder(root, "Server-1.13", withHistory: false, ("ROUTEY", card));
        using (var c = Open(Path.Combine(folder, "ServerInfinite.db")))
        {
            Exec(c, "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" TEXT NOT NULL PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL)");
            Exec(c, "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20250629092913_InitDatabase','9.0.0'),('20261026034120_AddRouteBattleData','9.0.0')");
            long id;
            using (var q = c.CreateCommand()) { q.CommandText = "SELECT Id FROM exvs2ob_card_profile LIMIT 1"; id = (long)q.ExecuteScalar()!; }
            for (var d = 1; d <= 6; d++)   // more difficulties than the first three
                Insert(c, "exvs2ob_route_battle_high_score", new() { ["CardId"] = id, ["Difficulty"] = d, ["ClearTime1"] = 100 + d, ["ClearScore1"] = 1000 * d, ["TotalClearScore"] = 5000 * d, ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        }
        var (store, imp) = NewServer(Temp("srv"));
        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal("Server-Infinite 1.13 (MMMIYon build)", p.Format);
        Assert.Equal(0, p.ServerId);
        Assert.True(p.ParityOk);
        var r = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal(1, r.Import);
        var rec = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!;
        var scores = rec.LoadCard.PilotDataGroup.HighScoreInfo.OrderBy(h => h.Difficulty).ToList();
        Assert.Equal(new uint[] { 1, 2, 3, 4, 5, 6 }, scores.Select(h => h.Difficulty).ToArray());
        Assert.Equal(6000u, scores[5].ClearScore1);
        Assert.Equal(30000u, scores[5].TotalClearScore);
        // importing again adds no card and no second set of scores
        var again = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal((0, 1), (again.Import, again.AlreadyHere));
        Assert.Equal(1, store.CardCount());
        rec = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!;
        Assert.Equal(6, rec.LoadCard.PilotDataGroup.HighScoreInfo.Count);
    }

    [Fact]
    public void Upstream_folder_without_migration_history_still_imports()
    {
        var root = Temp("up2");
        var folder = UpstreamFolder(root, "poc", withHistory: false, ("POC", FakeCard.Make(7201)));
        var (_, imp) = NewServer(Temp("srv"));
        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal(0, p.ServerId);
        Assert.Equal("previous card server", p.Format);
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
    }

    [Fact]
    public void ServerJson_with_an_OnlineTag_but_no_ServerId_still_asks_for_it()
    {
        var root = Temp("cfg");
        var cfg = Path.Combine(root, "server.json");
        File.WriteAllText(cfg, "{ \"CardServerConfig\": { \"OnlineTag\": { \"Enabled\": true } } }");
        Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x.db", OldConfigPath = cfg, WebUi = true }));
        File.WriteAllText(cfg, "{ \"CardServerConfig\": { } }");
        Assert.Equal(0, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x.db", OldConfigPath = cfg, WebUi = true }).Id);
        File.WriteAllText(Path.Combine(root, "tag_server_id.txt"), "12");
        Assert.Equal(12, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x.db", OldConfigPath = cfg, WebUi = true }).Id);
    }

    [Fact]
    public void Cab_card_missing_from_the_chosen_folder_points_at_the_folder_that_has_it_masked()
    {
        var root = Temp("re");
        var mine = FakeCard.Make(7301); var other = FakeCard.Make(7302);
        var chosen = UpstreamFolder(root, "mm-server", true, ("OTHER", other));
        var right = UpstreamFolder(root, "mm-server2", true, ("MINE", mine));
        Directory.CreateDirectory(Path.Combine(root, "not-a-server"));
        var (_, imp) = NewServer(Temp("srv"));

        var p = imp.Preview(new OldDbImport.Request { Path = chosen }, setupMode: false);
        imp.CheckCabCards(p, chosen, new (string, string?)[] { ("V29", mine.AccessCode), ("V29 P2", other.AccessCode), ("empty", null) });
        Assert.Equal(new[] { ("V29", false), ("V29 P2", true) }, p.CabCards.Select(c => (c.Cab, c.Found)).ToArray());
        var f = Assert.Single(p.OtherFolders);
        Assert.Equal(right, f.Path);
        Assert.Equal(0, f.ServerId);
        Assert.Equal(1, f.Cards);
        Assert.Equal(new[] { "…" + mine.AccessCode[^4..] + " (V29)" }, f.Has);
        var json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain(mine.AccessCode, json); Assert.DoesNotContain(other.AccessCode, json);

        var ok = imp.Preview(new OldDbImport.Request { Path = right }, setupMode: false);
        imp.CheckCabCards(ok, right, new (string, string?)[] { ("V29", mine.AccessCode.ToLowerInvariant()) });
        Assert.True(Assert.Single(ok.CabCards).Found);
        Assert.Empty(ok.OtherFolders);
    }

    [Fact]
    public void MaskCode_shows_only_the_last_four()
    {
        Assert.Equal("…CDEF", OldDbImport.MaskCode(" 0123456789abcdef "));
        Assert.Equal("…", OldDbImport.MaskCode("ABC"));
        Assert.Equal("…", OldDbImport.MaskCode(null));
    }

    [Fact]
    public async Task Ready_endpoint_lists_each_condition_and_import_refuses_with_the_reason()
    {
        var root = Temp("cl");
        var a = FakeCard.Make(7401);
        var folder = UpstreamFolder(root, "EXVS2-IB-Server", true, ("READY", a));
        await using var c = await TestClient.Start();

        var r = await c.Get("api/op/import/ready");
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(120, r["idleSeconds"]!.GetValue<int>());
        Assert.Equal(new[] { "cabs", "lm", "busy" }, r["checks"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()).ToArray());
        Assert.All(r["checks"]!.AsArray(), x => Assert.True(x!["ok"]!.GetValue<bool>()));
        Assert.Null(c.Rt.ImportBlocked());

        c.Rt.Patches.MarkApplyingForTest(true);
        r = await c.Get("api/op/import/ready");
        Assert.False(r["ok"]!.GetValue<bool>());
        var busy = r["checks"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == "busy")!;
        Assert.False(busy["ok"]!.GetValue<bool>());
        Assert.Contains("patched", busy["detail"]!.GetValue<string>());
        var refused = await c.PostRaw("api/op/import", new { path = folder, apply = true });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("An exe is being patched", await refused.Content.ReadAsStringAsync());
        c.Rt.Patches.MarkApplyingForTest(false);

        var games = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = games, name = "V29" });
        File.WriteAllText(Path.Combine(games, "card.ini"), $"[card]\r\naccessCode={a.AccessCode}\r\nchipId={a.ChipId}\r\n");
        var exe = Path.Combine(games, ExactExeRunningCheck.CabExe);
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => new string?[] { exe }));
        r = await c.Get("api/op/import/ready");
        Assert.False(r["checks"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == "cabs")!["ok"]!.GetValue<bool>());
        Assert.Contains("Close it", r["reason"]!.GetValue<string>());
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()));

        // The preview checks the cab's card.ini against the database (masked), and the import runs once all is green.
        var prev = await c.Post("api/op/import/preview", new { path = folder });
        Assert.Equal(0, prev["serverId"]!.GetValue<int>());
        var cab = Assert.Single(prev["cabCards"]!.AsArray())!;
        Assert.True(cab["found"]!.GetValue<bool>());
        Assert.Equal("…" + a.AccessCode[^4..], cab["code"]!.GetValue<string>());
        Assert.Equal("…" + a.AccessCode[^4..], prev["cardList"]![0]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(a.AccessCode, prev.ToJsonString());
        Assert.True((await c.Get("api/op/import/ready"))["ok"]!.GetValue<bool>());
        Assert.Equal(1, (await c.Post("api/op/import", new { path = folder, apply = true }))["import"]!.GetValue<int>());
    }

    [Fact]
    public void Import_page_and_setup_step_carry_the_requirements_panel()
    {
        foreach (var page in new[] { "settings.html", "setup.html" })
        {
            var html = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(page)!);
            Assert.Contains("id=\"impreq\"", html);
            Assert.Contains("id=\"impchecks\"", html);
            Assert.Contains("When you can import", html);
            Assert.Contains("Your progress is imported onto a new card on this Client", html);   // [2026-12-02 item 3]
            Assert.DoesNotContain("Don't insert a card on a cab before it's imported", html);
            Assert.Contains("never changes the old server's folder", html);
            Assert.Contains("skipped", html);
            Assert.Contains("Server-Infinite-v1.2.0", html);
        }
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("/api/op/import/ready", js);
        Assert.Contains("Import is off: ", js);
        Assert.Contains("cabCards", js);
        Assert.Contains("otherFolders", js);
        Assert.Contains("cardList", js);
        var css = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("app.css")!);
        Assert.Contains(".impchecks", css);
    }
}
