using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// "Import from old card server" (docs/OLD-DB-IMPORT.md): preview, backup-then-import, undo, conflicts, schema drift,
/// and that the old database is never written and nothing secret is shown. All databases here are synthetic.
/// </summary>
public sealed class OldDbImportTests : IDisposable
{
    private readonly List<string> _dirs = new();
    private readonly List<(string Level, string Text)> _log = new();

    private (CardStore Store, OldDbImport Imp, string Backups) NewServer()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-oldimp-" + Guid.NewGuid().ToString("n")[..10]);
        _dirs.Add(dir);
        var db = new Database(Path.Combine(dir, "data", Database.FileName));
        db.Migrate();
        var store = new CardStore(db);
        var backups = Path.Combine(dir, "data", "backups");
        return (store, new OldDbImport(store, backups, (l, t) => { lock (_log) _log.Add((l, t)); }), backups);
    }

    /// <summary>The fixture laid out like an old server folder: Server.exe, Configurations\server.json (ServerId 3) and ServerInfinite.db.</summary>
    private static string OldServerFolder(LegacyFixture f, int serverId = 3)
    {
        var dir = Path.Combine(f.Dir, "server");
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        File.WriteAllText(Path.Combine(dir, "Server.exe"), "not a program");
        File.WriteAllText(Path.Combine(dir, "Configurations", "server.json"), "{ \"OnlineTag\": { \"ServerId\": " + serverId + " } }");
        SqliteConnection.ClearAllPools();
        File.Copy(f.DbPath, Path.Combine(dir, "ServerInfinite.db"));
        return dir;
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));

    private static void Sql(string db, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Preview_from_the_old_server_folder_counts_and_maps_and_writes_nothing_anywhere()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(501), "ALPHA", 4, 2, battles: 2);
        f.AddCard(FakeCard.Make(502), "", 0, 0, battles: 0);
        var folder = OldServerFolder(f);
        var before = Snapshot(folder);
        var (store, imp, backups) = NewServer();

        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: true);

        Assert.True(p.DryRun);
        Assert.Equal("old-server", p.Kind);
        Assert.Equal("ServerInfinite.db", p.SourceFile);
        Assert.Equal((2L, 1, 2, 0), (p.Cards, p.Players, p.Import, p.AlreadyHere));
        Assert.Equal(3, p.ServerId);
        Assert.Equal(2, p.Battles);
        Assert.True(p.ParityOk);
        Assert.True(p.OriginalUnchanged);
        Assert.Contains(p.Categories, c => c.Name.StartsWith("Win / loss") && c.Status == "imported" && c.Rows == 2);
        Assert.Contains(p.Categories, c => c.Name.StartsWith("Match history") && c.Status == "imported");
        Assert.Contains(p.Categories, c => c.Status == "not-carried" && c.Name == "ms pvp stat");
        Assert.Contains(p.NotCarried, n => n.StartsWith("invalid visit"));
        Assert.Contains(p.NotCarried, n => n.Contains("Friends"));
        Assert.Equal(0, store.CardCount());
        Assert.False(Directory.Exists(backups) && Directory.GetFiles(backups).Length > 0);
        // The old server folder is byte for byte the same, and no -wal / -shm / -journal appeared next to it.
        Assert.Equal(before, Snapshot(folder));
    }

    [Fact]
    public void Import_backs_up_first_and_undo_restores_the_previous_database()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(511), "ALPHA", 4, 2, battles: 1);
        f.AddCard(FakeCard.Make(512), "BRAVO", 1, 1, battles: 0);
        var folder = OldServerFolder(f);
        var (store, imp, backups) = NewServer();
        var local = store.Create(CardKeys.Derive(FakeCard.Make(519).AccessCode, FakeCard.Make(519).ChipId), TestServer.BaseConfig()).Card;

        var r = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.False(r.DryRun);
        Assert.Equal(2, r.Import);
        Assert.NotNull(r.Backup);
        Assert.True(File.Exists(Path.Combine(backups, r.Backup!)));
        Assert.Equal(3, store.CardCount());
        var u = imp.LastImport();
        Assert.NotNull(u);
        Assert.Equal(0, u!.CardsChangedSince);
        Assert.Contains(store.AuditLog(null, 10), a => a.Action == "legacy-import");

        var (restored, saved) = imp.Undo(force: false);
        Assert.Equal(r.Backup, restored);
        Assert.True(File.Exists(Path.Combine(backups, saved)));
        Assert.Equal(1, store.CardCount());
        Assert.NotNull(store.FindById(local.CardId));
        Assert.Null(imp.LastImport());
        Assert.Throws<LegacyImportException>(() => imp.Undo(force: false));
        // Importing again after the undo works (the cards are new again).
        Assert.Equal(2, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true).Import);
    }

    [Fact]
    public void Undo_after_cards_were_played_needs_confirmation()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(521), "ALPHA", 4, 2, battles: 0);
        var folder = OldServerFolder(f);
        var (store, imp, _) = NewServer();
        imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true);
        Sql(store.Database.Path, $"UPDATE cards SET updated_at = {DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120}");
        Assert.Equal(1, imp.LastImport()!.CardsChangedSince);
        var ex = Assert.Throws<LegacyImportException>(() => imp.Undo(force: false));
        Assert.Contains("played after the import", ex.Message);
        imp.Undo(force: true);
        Assert.Equal(0, store.CardCount());
    }

    [Fact]
    public void Conflicts_are_skipped_by_default_and_overwritten_only_when_asked()
    {
        using var f = new LegacyFixture();
        var oldId = f.AddCard(FakeCard.Make(531), "ALPHA", 4, 2, battles: 1);
        var (store, imp, _) = NewServer();
        var folder = OldServerFolder(f);
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true).Import);

        // The old server kept running: the card has more wins now.
        Directory.Delete(folder, true);
        f.Exec($"UPDATE exvs2ob_battle_win_loss_record SET TotalWin = 9 WHERE CardId = {oldId}");
        folder = OldServerFolder(f);

        var skip = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.Equal((0, 1, 0), (skip.Import, skip.AlreadyHere, skip.Overwrite));
        Assert.Single(skip.Conflicts);
        Assert.Equal("ALPHA", skip.Conflicts[0].OldName);
        Assert.True(skip.Conflicts[0].CanOverwrite);

        var over = imp.Import(new OldDbImport.Request { Path = folder, Overwrite = true }, setupMode: true);
        Assert.Equal((0, 1, true), (over.Import, over.Overwrite, over.ParityOk));
        Assert.Equal(1, store.CardCount());
        var card = store.FindByUid(CardKeys.Derive(FakeCard.Make(531).AccessCode, FakeCard.Make(531).ChipId).Uid)!;
        Assert.Equal(9u, card.Profile.TotalWin);
        Assert.Equal(3_000_000u + (uint)oldId, card.PilotId);
        // History is not duplicated by the second pass.
        Assert.Equal(1, store.ResultCount(card.CardId));
    }

    [Fact]
    public void After_setup_overwrite_never_touches_cards_made_or_played_here()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(541), "LOCAL", 4, 2, battles: 0);   // also registered on the new server
        f.AddCard(FakeCard.Make(542), "IMPORTED", 1, 1, battles: 0);  // imported earlier, untouched since
        f.AddCard(FakeCard.Make(543), "PLAYED", 1, 1, battles: 0);    // imported earlier, played since
        var folder = OldServerFolder(f);
        var (store, imp, _) = NewServer();
        var local = store.Create(CardKeys.Derive(FakeCard.Make(541).AccessCode, FakeCard.Make(541).ChipId), TestServer.BaseConfig()).Card;
        Assert.Equal(2, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
        var played = store.FindByUid(CardKeys.Derive(FakeCard.Make(543).AccessCode, FakeCard.Make(543).ChipId).Uid)!;
        Sql(store.Database.Path, $"UPDATE cards SET updated_at = {DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120} WHERE card_id = {played.CardId}");

        var r = imp.Import(new OldDbImport.Request { Path = folder, Overwrite = true }, setupMode: false);
        Assert.Equal((0, 1, 2), (r.Import, r.Overwrite, r.OverwriteRefused));
        Assert.Contains(r.Conflicts, c => c.OldName == "LOCAL" && !c.CanOverwrite && c.Why!.Contains("made on this server"));
        Assert.Contains(r.Conflicts, c => c.OldName == "PLAYED" && !c.CanOverwrite && c.Why!.Contains("played"));
        Assert.Contains(r.Conflicts, c => c.OldName == "IMPORTED" && c.CanOverwrite);
        var after = store.FindById(local.CardId)!;
        Assert.Equal(local.Revision, after.Revision);
        Assert.Equal(local.Profile.TotalWin, after.Profile.TotalWin);
        Assert.Equal(played.Revision, store.FindById(played.CardId)!.Revision);
    }

    [Fact]
    public void Missing_and_unknown_columns_import_with_warnings()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(551), "ALPHA", 4, 2, battles: 0);
        f.Exec("ALTER TABLE exvs2ob_battle_player_level DROP COLUMN BadgeId");
        f.Exec("DROP TABLE exvs2ob_player_profile");
        f.Exec("ALTER TABLE exvs2ob_battle_win_loss_record ADD COLUMN FutureCounter INTEGER DEFAULT 7");
        var folder = OldServerFolder(f);
        var (store, imp, _) = NewServer();

        var r = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.Equal((1, true), (r.Import, r.ParityOk));
        Assert.Equal(4u, store.FindByUid(CardKeys.Derive(FakeCard.Make(551).AccessCode, FakeCard.Make(551).ChipId).Uid)!.Profile.TotalWin);
        Assert.Contains(r.Warnings, w => w.Contains("BadgeId") && w.Contains("missing"));
        Assert.Contains(r.Warnings, w => w.Contains("player profile") && w.Contains("no "));
        Assert.Contains(r.KeptNotUsed, w => w.Contains("FutureCounter"));
        Assert.Contains(_log, l => l.Level == "info" && l.Text.Contains("have no field in the game's card data")); Assert.DoesNotContain(_log, l => l.Text.Contains("FutureCounter"));
        Assert.Contains(r.Categories, c => c.Name.StartsWith("Profile visibility") && c.Status == "missing");
        Assert.Contains(_log, l => l.Level == "warn" && l.Text.Contains("BadgeId"));
    }

    [Fact]
    public void Nothing_secret_reaches_the_preview_or_the_log()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(561); var b = FakeCard.Make(562);
        var id = f.AddCard(a, "ALPHA", 4, 2, battles: 1);
        f.AddCard(b, "NOCODE", 1, 1, battles: 0, accessCodeOverride: "");
        var folder = OldServerFolder(f);
        var (_, imp, _) = NewServer();
        var r = imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.Equal(1, r.Invalid);
        var text = JsonSerializer.Serialize(r) + string.Join("\n", _log.Select(l => l.Text));
        foreach (var secret in new[] { a.AccessCode, a.ChipId, b.ChipId, "FAKECHIP", "9999000000", (3_000_000 + id).ToString() })
            Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain("#" + (id + 1), text);   // old card numbers are masked
        Assert.Contains("#…", text);
        Assert.DoesNotContain(folder, string.Join("\n", _log.Select(l => l.Text)));
    }

    [Fact]
    public void A_running_old_server_is_read_through_a_copy_without_touching_its_files()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(571), "ALPHA", 4, 2, battles: 0);
        var folder = OldServerFolder(f);
        var live = Path.Combine(folder, "ServerInfinite.db");
        // Simulate the old server holding the database open in WAL mode with an uncheckpointed write.
        using var server = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = live, Pooling = false }.ToString());
        server.Open();
        using (var cmd = server.CreateCommand()) { cmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;"; cmd.ExecuteNonQuery(); }
        using (var cmd = server.CreateCommand()) { cmd.CommandText = "UPDATE exvs2ob_card_profile SET UserName = 'RENAMED'"; cmd.ExecuteNonQuery(); }
        Assert.True(new FileInfo(live + "-wal").Length > 0);
        var before = Snapshot(folder);
        var (_, imp, _) = NewServer();

        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.Equal(1, p.Import);
        Assert.Contains(p.Warnings, w => w.Contains("-wal"));
        Assert.Equal(before, Snapshot(folder));
        // The old server can still write: nothing was locked.
        using (var cmd = server.CreateCommand()) { cmd.CommandText = "UPDATE exvs2ob_card_profile SET Gp = Gp + 1"; Assert.Equal(1, cmd.ExecuteNonQuery()); }
    }

    [Fact]
    public void A_cardserver_db_from_an_earlier_build_imports_its_cards_and_history()
    {
        var (oldStore, _, _) = NewServer();
        var keys = CardKeys.Derive(FakeCard.Make(581).AccessCode, FakeCard.Make(581).ChipId);
        var card = oldStore.Create(keys, TestServer.BaseConfig()).Card;
        oldStore.Update(card.CardId, c => { c.Profile.TotalWin = 5; c.User.PlayerName = "OLDBUILD"; return true; });
        oldStore.RecordResult(card.CardId, card.Uid, "test", new byte[] { 1, 2, 3 }, DateTimeOffset.UtcNow, null, true, "mm", null);
        SqliteConnection.ClearAllPools();
        var folder = Path.GetDirectoryName(oldStore.Database.Path)!;
        var (store, imp, _) = NewServer();

        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: true);
        Assert.Equal(("this-server", 1, 1), (p.Kind, p.Import, p.Battles));
        var r = imp.Import(new OldDbImport.Request { Path = oldStore.Database.Path }, setupMode: true);
        Assert.Equal(1, r.Import);
        var got = store.FindByUid(keys.Uid)!;
        Assert.Equal((5u, "OLDBUILD", card.PilotId), (got.Profile.TotalWin, got.Name, got.PilotId));
        Assert.Equal(1, store.ResultCount(got.CardId));
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: true).AlreadyHere);
    }

    [Fact]
    public void Bad_paths_are_explained()
    {
        var (store, imp, _) = NewServer();
        Assert.Contains("full path", Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = "server\\x.db" }, true)).Message);
        Assert.Contains("own database", Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = store.Database.Path }, true)).Message);
        var empty = Path.Combine(Path.GetTempPath(), "exvs2-oldimp-empty-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(empty); _dirs.Add(empty);
        Assert.Contains("No database", Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = empty }, true)).Message);
        File.WriteAllText(Path.Combine(empty, "notes.db"), "hello, not sqlite at all");
        Assert.Contains("not a SQLite", Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = empty }, true)).Message);
        // Old database without its server.json next to it: ask for the ServerId.
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(591), "ALPHA", 1, 1, 0);
        Assert.Contains("ServerId", Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = f.DbPath }, true)).Message);
        Assert.Equal(1, imp.Preview(new OldDbImport.Request { Path = f.DbPath, ServerId = 2 }, true).Import);
    }

    [Fact]
    public void Nested_server_json_is_found_from_the_folder_and_from_the_db_path()
    {
        // Laid out like the user's _re\mm-server: ServerInfinite.db + Configurations\server.json with CardServerConfig.OnlineTag.
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(611), "ALPHA", 1, 1, 0);
        var dir = Path.Combine(f.Dir, "mm-server");
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        File.WriteAllText(Path.Combine(dir, "Configurations", "server.json"),
            "{ \"CardServerConfig\": { \"OnlineTag\": { \"Enabled\": true, \"ServerId\": 4, \"TagSecret\": \"FAKE-NOT-READ\" } } }");
        SqliteConnection.ClearAllPools();
        File.Copy(f.DbPath, Path.Combine(dir, "ServerInfinite.db"));
        var (_, imp, _) = NewServer();

        var byFolder = imp.Preview(new OldDbImport.Request { Path = dir }, setupMode: true);
        var byDb = imp.Preview(new OldDbImport.Request { Path = Path.Combine(dir, "ServerInfinite.db") }, setupMode: true);
        var quoted = imp.Preview(new OldDbImport.Request { Path = "\"" + Path.Combine(dir, "ServerInfinite.db") + "\"" }, setupMode: true);
        Assert.Equal((4, 4, 4), (byFolder.ServerId, byDb.ServerId, quoted.ServerId));
        Assert.Equal(1, byDb.Import);

        // No id anywhere: the web wording asks for More options, never a command-line flag.
        File.WriteAllText(Path.Combine(dir, "Configurations", "server.json"), "{ \"CardServerConfig\": { \"OnlineTag\": { \"ServerId\": 0 } } }");
        var msg = Assert.Throws<LegacyImportException>(() => imp.Preview(new OldDbImport.Request { Path = dir }, true)).Message;
        Assert.Contains("under More options", msg);
        Assert.DoesNotContain("--server-id", msg);
        Assert.Equal(9, imp.Preview(new OldDbImport.Request { Path = dir, ServerId = 9 }, true).ServerId);
    }

    [Fact]
    public void Masking_hides_card_numbers_pilot_ids_and_long_values()
    {
        Assert.Equal("old card #…: its pilot id … clashes", OldDbImport.Mask("old card #42: its pilot id 3000042 clashes"));
        Assert.DoesNotContain("1234567890123456", OldDbImport.Mask("code 1234567890123456"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var d in _dirs) { try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
