using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-13] Importing newer old-server databases: the label of MMMIYon 1.13.4 and later databases (whose history has
/// UpgradeToVersion120 and, from Dec 11, no AddRouteBattleData), empty favorite slots (suit 0), and command message sets
/// (the active set of each mode). All data here is synthetic (FAKE codes).
/// </summary>
public sealed class NewerOldDbImportTests : IDisposable
{
    private readonly List<string> _dirs = new();
    public void Dispose() { SqliteConnection.ClearAllPools(); foreach (var d in _dirs) try { Directory.Delete(d, true); } catch { } }

    private string Temp(string tag) { var d = Path.Combine(Path.GetTempPath(), "exvs2-newerimp-" + tag + "-" + Guid.NewGuid().ToString("n")[..8]); Directory.CreateDirectory(d); _dirs.Add(d); return d; }
    private static SqliteConnection Open(string db) { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()); c.Open(); return c; }
    private static void Exec(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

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

    /// <summary>An old server folder with one card and the given migration history.</summary>
    private (string Folder, FakeCard Card) Folder(string tag, string[] history)
    {
        var dir = Path.Combine(Temp(tag), "old");
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        File.WriteAllText(Path.Combine(dir, "Configurations", "server.json"), "{ \"CardServerConfig\": { \"AutoUpgradeDatabase\": true } }");
        var card = FakeCard.Make(7400 + _dirs.Count);
        using var s = typeof(NewerOldDbImportTests).Assembly.GetManifestResourceStream("server-infinite-1.2.0-upstream.sql")!;
        using var c = Open(Path.Combine(dir, "ServerInfinite.db"));
        Exec(c, new StreamReader(s).ReadToEnd());
        Exec(c, "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" (\"MigrationId\" TEXT NOT NULL PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL)");
        foreach (var h in history) Exec(c, $"INSERT INTO \"__EFMigrationsHistory\" VALUES ('{h}','9.0.0')");
        Insert(c, "exvs2ob_card_profile", new() { ["UserName"] = "NEWER", ["Gp"] = 100, ["AccessCode"] = card.AccessCode, ["ChipId"] = card.ChipId, ["SessionId"] = "FAKESESSION",
            ["UploadToken"] = "FAKEUPLOADTOKEN", ["UploadTokenExpiry"] = "2026-01-01", ["LastLoginCabinet"] = "FAKEPCB99999", ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        return (dir, card);
    }

    private static (CardStore Store, OldDbImport Imp) NewServer(string dir)
    {
        var db = new Database(Path.Combine(dir, "data", Database.FileName));
        db.Migrate();
        var store = new CardStore(db);
        return (store, new OldDbImport(store, Path.Combine(dir, "data", "backups"), (_, _) => { }));
    }

    private static long CardId(SqliteConnection c) { using var q = c.CreateCommand(); q.CommandText = "SELECT Id FROM exvs2ob_card_profile LIMIT 1"; return (long)q.ExecuteScalar()!; }

    [Theory]
    // 1.13.4: old history kept, plus UpgradeToVersion120 and AddClassGrade
    [InlineData("20250629092913_InitDatabase,20260530083847_PublishedDatabaseBaseline,20261026034120_AddRouteBattleData,20261031010000_UpgradeToVersion120,20261209082444_AddClassGrade", "Server-Infinite 1.13 (MMMIYon build)")]
    // Dec 11 on: old history dropped, UpgradeToVersion120 stays
    [InlineData("20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261209082444_AddClassGrade,20261210024418_AddNewsArticle,20261210145132_AddCommandMessageSets", "Server-Infinite 1.13 (MMMIYon build)")]
    // 1.13.5
    [InlineData("20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261209082444_AddClassGrade,20261212140933_AddPracticeRecords,20261213074228_AddPortalFriend", "Server-Infinite 1.13 (MMMIYon build)")]
    // EXVS2-IB-Server 1.2.0 and 1.3.0 stay labeled 1.2.0
    [InlineData("20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120", "Server-Infinite 1.2.0 (EXVS2-IB-Server)")]
    [InlineData("20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261212010000_UpgradeToVersion130", "Server-Infinite 1.2.0 (EXVS2-IB-Server)")]
    // older 1.13 line
    [InlineData("20250629092913_InitDatabase,20261026034120_AddRouteBattleData", "Server-Infinite 1.13 (MMMIYon build)")]
    public void Newer_MMMIYon_databases_get_the_113_label_and_120_databases_keep_theirs(string history, string expected)
    {
        var (folder, _) = Folder("label", history.Split(','));
        var (_, imp) = NewServer(Temp("srv"));
        var p = imp.Preview(new OldDbImport.Request { Path = folder }, setupMode: false);
        Assert.Equal(expected, p.Format);
        Assert.Equal(1, p.Cards);
    }

    [Fact]
    public void Empty_favorite_slots_with_suit_0_are_skipped()
    {
        var (folder, card) = Folder("fav", "20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261209082444_AddClassGrade".Split(','));
        using (var c = Open(Path.Combine(folder, "ServerInfinite.db")))
        {
            var id = CardId(c);
            foreach (var ms in new[] { 1101, 0, 7, 0, 0 })
                Insert(c, "exvs2ob_favourite_ms", new() { ["CardId"] = id, ["MstMobileSuitId"] = ms, ["BgmSettings"] = "", ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        }
        var (store, imp) = NewServer(Temp("srv"));
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
        var rec = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!;
        Assert.Equal(new uint[] { 1101, 7 }, rec.User.FavoriteMobileSuits.Select(f => f.MstMobileSuitId).ToArray());
    }

    [Fact]
    public void Command_message_sets_import_the_active_set_of_each_mode()
    {
        var (folder, card) = Folder("sets", "20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261210145132_AddCommandMessageSets".Split(','));
        using (var c = Open(Path.Combine(folder, "ServerInfinite.db")))
        {
            Exec(c, "DROP INDEX \"IX_exvs2ob_command_message_data_MessageSettingId_Mode\"");   // newer databases allow several sets per mode
            Exec(c, "ALTER TABLE exvs2ob_command_message_data ADD COLUMN \"SetIndex\" INTEGER NOT NULL DEFAULT 0");
            Exec(c, "ALTER TABLE exvs2ob_message_setting ADD COLUMN \"SoloActiveSet\" INTEGER NOT NULL DEFAULT 0");
            Exec(c, "ALTER TABLE exvs2ob_message_setting ADD COLUMN \"TeamActiveSet\" INTEGER NOT NULL DEFAULT 0");
            Exec(c, "ALTER TABLE exvs2ob_message_setting ADD COLUMN \"InstantTeamActiveSet\" INTEGER NOT NULL DEFAULT 0");
            var ms = Insert(c, "exvs2ob_message_setting", new() { ["CardId"] = CardId(c), ["SoloActiveSet"] = 1, ["TeamActiveSet"] = 2, ["InstantTeamActiveSet"] = 1, ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
            // several sets per mode; the last row of each mode is not the active one
            foreach (var (mode, set, text) in new[] { (0, 0, "S0"), (0, 1, "S1"), (0, 2, "S2"), (1, 0, "T0"), (1, 2, "T2"), (1, 1, "T1"), (2, 0, "I0"), (2, 1, "I1"), (2, 2, "I2") })
                Insert(c, "exvs2ob_command_message_data", new() { ["MessageSettingId"] = ms, ["Mode"] = mode, ["SetIndex"] = set, ["StartMessageText"] = text, ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        }
        var (store, imp) = NewServer(Temp("srv"));
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
        var mu = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!.LoadCard.MobileUserGroup;
        Assert.Equal(("S1", "T2", "I1"), (mu.SoloCommandMessages.StartMessageText, mu.TeamCommandMessages.StartMessageText, mu.InstantTeamCommandMessages.StartMessageText));
    }

    [Fact]
    public void Command_message_sets_with_no_row_for_the_active_set_import_empty_messages()
    {
        var (folder, card) = Folder("setsnone", "20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120,20261210145132_AddCommandMessageSets".Split(','));
        using (var c = Open(Path.Combine(folder, "ServerInfinite.db")))
        {
            Exec(c, "ALTER TABLE exvs2ob_command_message_data ADD COLUMN \"SetIndex\" INTEGER NOT NULL DEFAULT 0");
            Exec(c, "DROP INDEX \"IX_exvs2ob_command_message_data_MessageSettingId_Mode\"");
            Exec(c, "ALTER TABLE exvs2ob_message_setting ADD COLUMN \"SoloActiveSet\" INTEGER NOT NULL DEFAULT 0");
            var ms = Insert(c, "exvs2ob_message_setting", new() { ["CardId"] = CardId(c), ["SoloActiveSet"] = 2, ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
            Insert(c, "exvs2ob_command_message_data", new() { ["MessageSettingId"] = ms, ["Mode"] = 0, ["SetIndex"] = 0, ["StartMessageText"] = "S0", ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        }
        var (store, imp) = NewServer(Temp("srv"));
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
        var mu = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!.LoadCard.MobileUserGroup;
        Assert.Equal("", mu.SoloCommandMessages?.StartMessageText ?? "");
    }

    [Fact]
    public void Older_databases_without_sets_keep_one_row_per_mode()
    {
        var (folder, card) = Folder("nosets", "20260530083847_PublishedDatabaseBaseline,20261031010000_UpgradeToVersion120".Split(','));
        using (var c = Open(Path.Combine(folder, "ServerInfinite.db")))
        {
            var ms = Insert(c, "exvs2ob_message_setting", new() { ["CardId"] = CardId(c), ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
            foreach (var (mode, text) in new[] { (0, "SOLO"), (1, "TEAM"), (2, "INSTANT") })
                Insert(c, "exvs2ob_command_message_data", new() { ["MessageSettingId"] = ms, ["Mode"] = mode, ["StartMessageText"] = text, ["CreateTime"] = "2026-01-01", ["UpdateTime"] = "2026-01-01" });
        }
        var (store, imp) = NewServer(Temp("srv"));
        Assert.Equal(1, imp.Import(new OldDbImport.Request { Path = folder }, setupMode: false).Import);
        var mu = store.FindById(Assert.Single(store.FindByAccessCode(card.AccessCode)))!.LoadCard.MobileUserGroup;
        Assert.Equal(("SOLO", "TEAM", "INSTANT"), (mu.SoloCommandMessages.StartMessageText, mu.TeamCommandMessages.StartMessageText, mu.InstantTeamCommandMessages.StartMessageText));
    }
}
