using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>One-time import from the previous card server's database (synthetic fixtures only).</summary>
public class LegacyImportTests
{
    private static LegacyImportOptions Opt(LegacyFixture f, bool apply, int? serverId = 1) =>
        new() { SourcePath = f.DbPath, ServerId = serverId, Apply = apply, Label = "old" };

    [Fact]
    public async Task Dry_run_writes_nothing_then_apply_keeps_identity_stats_history_and_settings()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(301); var b = FakeCard.Make(302);
        f.AddCard(a, "ALPHA", wins: 12, losses: 8, battles: 3);
        f.AddCard(b, "BRAVO", wins: 1, losses: 0, battles: 1);
        f.Exec("INSERT INTO exvs2ob_invalid_visit(Token, Ip) VALUES('FAKETOKEN', 'FAKEIP')");
        await using var s = await TestServer.Start();

        var dry = LegacyImport.Run(s.Ctx.Cards, Opt(f, apply: false));
        Assert.True(dry.DryRun);
        Assert.Equal((2L, 2, 2, 0, 0), (dry.CardsInSource, dry.Importable, dry.Imported, dry.AlreadyPresent, dry.PilotIdConflicts));
        Assert.Equal((4, 16, 8), (dry.Battles, dry.BattleParticipants, dry.BattleActions));
        Assert.Equal((13L, 8L), (dry.SourceTotalWin, dry.SourceTotalLose));
        Assert.True(dry.ParityOk);
        Assert.True(dry.SourceUnchanged);
        Assert.Contains("exvs2ob_invalid_visit", dry.TablesNotPerCard);
        Assert.Contains("PrestigeId", dry.PreservedOnly["exvs2ob_battle_player_level"]);
        Assert.Contains("TotalBattleCount", dry.PreservedOnly["exvs2ob_ms_pvp_stat"]);
        Assert.DoesNotContain(dry.PreservedOnly.Values.SelectMany(v => v), c => LegacyImport.SecretColumns.Contains(c));
        Assert.Equal(0, s.Ctx.Cards.CardCount());

        var rep = LegacyImport.Run(s.Ctx.Cards, Opt(f, apply: true));
        Assert.False(rep.DryRun);
        Assert.Equal((2, 4), (rep.Imported, rep.HistoryRowsWritten));
        Assert.Equal(2, s.Ctx.Cards.CardCount());

        var rec = s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        Assert.Equal(1_000_001u, rec.PilotId);   // ServerId 1 x 1,000,000 + card 1: the id the matchmaker already knows
        Assert.Equal("ALPHA", rec.Name);
        Assert.Equal("legacy:old", rec.Origin);
        var p = rec.Profile;
        Assert.Equal((12u, 8u, 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u), (p.TotalWin, p.TotalLose, p.ShuffleWin, p.ShuffleLose, p.TeamWin, p.TeamLose, p.ClassSoloWin, p.ClassSoloLose, p.ClassTeamWin, p.ClassTeamLose));
        Assert.Equal((9u, 10u, 11u, 12u), (p.FesWin, p.FesLose, p.FreeWin, p.FreeLose));
        Assert.Equal((7u, 345u, 3u, 1612.5f, 2u, 6u, 2u, 1488.25f), (p.PlayerLevelId, p.PlayerExp, p.ClassIdSolo, p.RateSolo, p.GradeSolo, p.TopPointRankNumSolo, p.ClassIdTeam, p.RateTeam));
        Assert.Equal(1_763_400_000ul, p.LastPlayedAt);
        var u = rec.User;
        Assert.Equal((1234u, 3u, 40, 2u, true, false, 4u), (u.Gp, u.BadgeId, u.BadgeExp, u.OpenRecord, u.OpenPlayerLevel, u.OpenSkillpoint, u.GamePadStyle));
        Assert.Equal((77u, "HELLO"), (u.CustomizeGroup.DefaultTitleCustomize.TitleTextId, u.CustomizeGroup.DefaultTitleCustomize.CustomText));
        Assert.Single(u.SkinChangeMobilesuits);
        var lc = rec.LoadCard;
        Assert.Equal(2, lc.PilotDataGroup.MsSkills.Count);
        Assert.Equal(15u, lc.PilotDataGroup.MsSkills.Single(m => m.MstMobileSuitId == 1101).MsUsedNum);
        var mu = lc.MobileUserGroup;
        Assert.Equal((11u, 12u, 1u), (mu.Gamepad.XKey, mu.Gamepad.YKey, mu.Gamepad.AKey));
        Assert.Equal(CommandMessagePostion.CmpLeft, mu.MessagePosition);
        Assert.Equal(("GO", "GG", "T", "I"), (mu.SoloCommandMessages.StartMessageText, mu.SoloCommandMessages.EndMessageText, mu.TeamCommandMessages.StartMessageText, mu.InstantTeamCommandMessages.StartMessageText));
        Assert.Equal(2, mu.TagTeams.Count);
        Assert.Equal((2_000_004u, "PARTNER", 9999u, 1u), (mu.TagTeams[0].PartnerId, mu.TagTeams[0].PartnerName, mu.TagTeams[0].GroupTagPoint, mu.TagTeams[0].TagStatus));
        Assert.Equal(1_000_099u, mu.TagTeams[1].PartnerId);   // a same-server partner gets its wire id too
        foreach (var m in new Google.Protobuf.IMessage[] { rec.Profile, rec.User, rec.LoadCard }) Assert.Empty(ProtoRequired.Missing(m));

        // History: one ledger row per old battle, stored only (the totals above already count them).
        var results = s.Ctx.Cards.Results(rec.CardId, 50);
        Assert.Equal(3, results.Count);
        Assert.All(results, r => { Assert.Equal("legacy-battle", r.Kind); Assert.False(r.Applied); Assert.Equal("legacy:old", r.Matchmaker); });
        Assert.Contains(results, r => r.Mode == (int)OnlineMatchingMode.OmmClass);

        // Secrets never leave the source: not in the preserved data, not in any history payload.
        var all = Dump(s.Ctx.Db.Path);
        foreach (var secret in new[] { a.AccessCode, a.ChipId, b.AccessCode, b.ChipId, "FAKESESSION", "FAKEUPLOADTOKEN", "FAKEPCB99999", "FAKETOKEN", "FAKEIP" })
            Assert.DoesNotContain(secret, all);
        Assert.Contains("TotalBattleCount", all);   // kept for later (no field yet)
    }

    [Fact]
    public async Task Re_running_is_idempotent_and_the_cab_sees_the_same_card()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(311);
        f.AddCard(a, "ALPHA", 5, 5, battles: 2);
        await using var s = await TestServer.Start();
        Assert.Equal(1, LegacyImport.Run(s.Ctx.Cards, Opt(f, true)).Imported);
        var again = LegacyImport.Run(s.Ctx.Cards, Opt(f, true));
        Assert.Equal((0, 1, 0), (again.Imported, again.AlreadyPresent, again.HistoryRowsWritten));
        // Even with a wrong server id, the card is recognised by its identity and not imported twice.
        var wrongId = LegacyImport.Run(s.Ctx.Cards, Opt(f, true, serverId: 9));
        Assert.Equal((0, 1), (wrongId.Imported, wrongId.AlreadyPresent));
        Assert.Equal(1, s.Ctx.Cards.CardCount());
        var rec = s.Ctx.Cards.FindByPilot(1_000_001)!;
        Assert.Equal(2, s.Ctx.Cards.ResultCount(rec.CardId));

        // The cab inserts the card: it is not new, it has the old pilot id and the old stats, and every reply is complete.
        var cab = new FakeCab();
        var pre = await s.Send(cab.PreLoad(a));
        Assert.False(pre.PreLoadCard.IsNewCard);
        var (session, pilot) = await cab.Login(s, a);
        Assert.Equal(1_000_001u, pilot);
        Assert.Equal(1, s.Ctx.Cards.CardCount());
        var after = s.Ctx.Cards.FindByPilot(pilot)!;
        Assert.Equal((5u, 5u), (after.Profile.TotalWin, after.Profile.TotalLose));

        // A new result counts once on top of the imported totals.
        await s.Send(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, 1_763_500_000));
        Assert.Equal(6u, s.Ctx.Cards.FindByPilot(pilot)!.Profile.TotalWin);
    }

    [Fact]
    public async Task Only_the_card_owner_can_edit_an_imported_card()
    {
        using var f = new LegacyFixture();
        var mine = FakeCard.Make(321);
        f.AddCard(mine, "MINE", 2, 1, battles: 1);
        await using var s = await TestServer.Start();
        LegacyImport.Run(s.Ctx.Cards, Opt(f, true));
        var id = s.Ctx.Cards.FindByPilot(1_000_001)!.CardId;

        foreach (var path in new[] { "name", "settings", "teams", "friends", "stats" })
        {
            var r = await s.Admin.PostAsync($"admin/v1/cards/{id}/{path}", new StringContent("{\"name\":\"HACKED\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await new OwnerClient(s.Owner, CardKeys.Derive(mine.AccessCode, "FAKECHIPWRONG").Key)
            .SignIn(CardKeys.Derive(mine.AccessCode, mine.ChipId).Uid)).StatusCode);

        var me = OwnerClient.For(s, mine);
        Assert.Equal(HttpStatusCode.OK, (await me.SignIn()).StatusCode);
        var (st, card) = await me.Call(HttpMethod.Get, "owner/v1/me");
        Assert.Equal(200, st);
        Assert.Equal(1_000_001u, (uint)card!["pilotId"]!);
        Assert.Equal(2, (int)card["stats"]!["totalWin"]!);
        var ok = await me.Call(HttpMethod.Post, "owner/v1/me/name", new JsonObject { ["name"] = "RENAMED", ["revision"] = (long)card["revision"]! });
        Assert.Equal(200, ok.Status);
    }

    [Fact]
    public async Task Pilot_id_clash_and_bad_identity_are_reported_not_imported()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(331), "CLASH", 1, 1, 0);
        f.AddCard(FakeCard.Make(332), "NOCODE", 1, 1, 0, accessCodeOverride: "");
        f.AddCard(FakeCard.Make(331), "TWICE", 1, 1, 0);   // the same physical card twice in the source
        await using var s = await TestServer.Start();
        await new FakeCab().Login(s, FakeCard.Make(339));
        var existing = s.Ctx.Cards.FindByUid(CardKeys.Derive(FakeCard.Make(339).AccessCode, FakeCard.Make(339).ChipId).Uid)!;
        // Force the clash: give the existing local card the pilot id the first old card needs.
        s.Ctx.Cards.Update(existing.CardId, c => { c.PilotId = 1_000_001; return true; });
        using (var c = s.Ctx.Db.Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE cards SET pilot_id = 1000001 WHERE card_id = " + existing.CardId; cmd.ExecuteNonQuery(); }

        var rep = LegacyImport.Run(s.Ctx.Cards, Opt(f, true));
        Assert.Equal((0, 1, 1, 1), (rep.Imported, rep.PilotIdConflicts, rep.InvalidIdentity, rep.DuplicateIdentityInSource));
        Assert.Equal(3, rep.Problems.Count);
        Assert.Equal(1, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public void Live_databases_and_wrong_files_are_refused()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(341), "X", 0, 0, 0);
        var store = NewStore(out var dir);
        try
        {
            // Next to the old server's program: that is the live file.
            File.WriteAllText(Path.Combine(f.Dir, "Server.exe"), "not really");
            var ex = Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, Opt(f, false)));
            Assert.Contains("LIVE", ex.Message);
            File.Delete(Path.Combine(f.Dir, "Server.exe"));
            Directory.CreateDirectory(Path.Combine(f.Dir, "Configurations"));
            Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, Opt(f, false)));
            Directory.Delete(Path.Combine(f.Dir, "Configurations"));

            // A non-empty -wal: still open, or the copy is missing writes.
            File.WriteAllText(f.DbPath + "-wal", "pending");
            Assert.Contains("Close the old card server first", Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, Opt(f, false))).Message);
            File.Delete(f.DbPath + "-wal");

            var notDb = Path.Combine(f.Dir, "notes.db");
            File.WriteAllText(notDb, "hello, this is not sqlite");
            Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, new LegacyImportOptions { SourcePath = notDb, ServerId = 1 }));
            Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, new LegacyImportOptions { SourcePath = store.Database.Path, ServerId = 1 }));
            Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, new LegacyImportOptions { SourcePath = Path.Combine(f.Dir, "missing.db"), ServerId = 1 }));
            Assert.Contains("--server-id", Assert.Throws<LegacyImportException>(() => LegacyImport.Run(store, Opt(f, false, serverId: null))).Message);

            // After all that, the copy itself is byte-for-byte unchanged and the import works.
            var before = File.ReadAllBytes(f.DbPath);
            Assert.Equal(1, LegacyImport.Run(store, Opt(f, true)).Imported);
            Assert.Equal(before, File.ReadAllBytes(f.DbPath));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void Server_id_comes_from_the_old_server_json_or_its_id_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-oldcfg-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        try
        {
            var cfg = Path.Combine(dir, "Configurations", "server.json");
            File.WriteAllText(cfg, "{ // comment\n \"OnlineTag\": { \"ServerId\": 2, \"TagSecret\": \"FAKE-NOT-READ\" }, }");
            Assert.Equal((2, "server.json OnlineTag.ServerId"), LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }));
            File.WriteAllText(cfg, "{ \"OnlineTag\": { \"ServerId\": 0 } }");
            Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }));
            File.WriteAllText(Path.Combine(dir, "tag_server_id.txt"), "17\n");
            Assert.Equal(17, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }).Id);
            Assert.Equal(3, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg, ServerId = 3 }).Id);
            Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", ServerId = 4001 }));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Server_id_is_found_under_CardServerConfig_like_the_real_old_server_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-oldcfg-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "Configurations"));
        try
        {
            var cfg = Path.Combine(dir, "Configurations", "server.json");
            // The real Server-Infinite layout (all values fake): OnlineTag nested under CardServerConfig.
            File.WriteAllText(cfg, """
                { "Logging": { "LogLevel": { "Default": "Information" } },
                  "CardServerConfig": { "PlayerList": { "Enabled": true },
                    "OnlineTag": { "Enabled": true, "ServerId": 5, "TagSecret": "FAKE-NOT-READ" } } }
                """);
            Assert.Equal((5, "server.json OnlineTag.ServerId"), LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }));
            // key names in any case, and a number written as a string
            File.WriteAllText(cfg, """{ "cardserverconfig": { "onlinetag": { "serverid": "6" } } }""");
            Assert.Equal(6, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }).Id);
            // a top-level OnlineTag with no id doesn't hide the nested one
            File.WriteAllText(cfg, """{ "OnlineTag": { "Enabled": false }, "CardServerConfig": { "OnlineTag": { "ServerId": 7 } } }""");
            Assert.Equal(7, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }).Id);
            // nested ServerIdFile is honoured too
            File.WriteAllText(cfg, """{ "CardServerConfig": { "OnlineTag": { "ServerId": 0, "ServerIdFile": "my_id.txt" } } }""");
            File.WriteAllText(Path.Combine(dir, "my_id.txt"), "8");
            Assert.Equal(8, LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }).Id);
            // web wording: no command-line flags
            File.WriteAllText(cfg, """{ "CardServerConfig": { "OnlineTag": { "ServerId": 0 } } }""");
            var web = Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg, WebUi = true })).Message;
            Assert.Contains("under More options", web);
            Assert.DoesNotContain("--server-id", web);
            var cli = Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg })).Message;
            Assert.Contains("--server-id", cli);
            Assert.DoesNotContain("--server-id", Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", ServerId = 4001, WebUi = true })).Message);
            File.WriteAllText(cfg, """{ "CardServerConfig": { "OnlineTag": { "ServerId": 999999 } } }""");
            Assert.Throws<LegacyImportException>(() => LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = "x", OldConfigPath = cfg }));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_wal_mode_copy_imports_and_leaves_no_temporary_files()
    {
        using var f = new LegacyFixture();
        f.AddCard(FakeCard.Make(361), "WAL", 1, 2, 1);
        f.Exec("PRAGMA journal_mode = WAL;");   // as the old server leaves it; the -wal is empty once closed
        SqliteConnection.ClearAllPools();
        foreach (var side in new[] { "-wal", "-shm" }) if (File.Exists(f.DbPath + side)) File.Delete(f.DbPath + side);
        var before = File.ReadAllBytes(f.DbPath);
        Assert.Equal(2, before[18]);
        static int Leftovers() => Directory.GetFiles(Path.GetTempPath(), "exvs2-legacy-*").Length;
        int start = Leftovers();
        var store = NewStore(out var dir);
        try
        {
            var rep = LegacyImport.Run(store, Opt(f, true));
            Assert.Equal((1, true, true), (rep.Imported, rep.ParityOk, rep.SourceUnchanged));
            // Other import tests run in parallel and briefly hold their own exvs2-legacy-* copies: wait for those to go.
            for (var i = 0; i < 40 && Leftovers() > start; i++) Thread.Sleep(50);
            Assert.True(Leftovers() <= start, "temporary copies were left behind");
            Assert.Equal(before, File.ReadAllBytes(f.DbPath));
            Assert.False(File.Exists(f.DbPath + "-shm"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("", new uint[0])]
    [InlineData("[1,2,3]", new uint[] { 1, 2, 3 })]
    [InlineData("4, 5 ;6", new uint[] { 4, 5, 6 })]
    [InlineData("junk", new uint[0])]
    public void Text_lists_parse(string text, uint[] expected) => Assert.Equal(expected, LegacyImport.Ids(text).ToArray());

    [Fact]
    public void Old_battle_mode_labels_map_to_matching_modes()
    {
        Assert.Equal(OnlineMatchingMode.OmmClass, LegacyImport.ModeOf("ClassMatchTeam"));
        Assert.Equal(OnlineMatchingMode.OmmFree, LegacyImport.ModeOf("FreeSolo"));
        Assert.Null(LegacyImport.ModeOf("OnlineOtherSolo"));
    }

    [Fact]
    public void Cli_dry_run_prints_counts_and_no_secrets()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(351);
        f.AddCard(a, "CLI", 3, 4, 2);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-cli-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var cfg = Path.Combine(dir, "cardserver.json");
            File.WriteAllText(cfg, "{ \"dataDir\": \"data\" }");
            var o = new StringWriter(); var e = new StringWriter();
            Assert.Equal(0, Cli.LegacyImportCli.Run(new[] { f.DbPath, "--server-id", "1" }, cfg, o, e));
            var text = o.ToString();
            Assert.Contains("DRY RUN", text);
            Assert.Contains("would import         : 1", text);
            Assert.Contains("wins 3 -> 3, losses 4 -> 4: OK", text);
            Assert.DoesNotContain(a.AccessCode, text);
            Assert.DoesNotContain(a.ChipId, text);
            Assert.Equal(2, Cli.LegacyImportCli.Run(Array.Empty<string>(), cfg, o, e));
            Assert.Equal(1, Cli.LegacyImportCli.Run(new[] { f.DbPath }, cfg, o, e));   // no server id
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }

    private static Core.Cards.CardStore NewStore(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "exvs2-store-" + Guid.NewGuid().ToString("n")[..8]);
        var db = new Core.Storage.Database(Path.Combine(dir, "cardserver.db"));
        db.Migrate();
        return new Core.Cards.CardStore(db);
    }

    private static string Dump(string dbPath)
    {
        var sb = new StringBuilder();
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        foreach (var (table, col) in new[] { ("legacy_cards", "extra"), ("results", "payload"), ("cards", "name"), ("audit", "detail") })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {col} FROM {table}";
            using var r = cmd.ExecuteReader();
            while (r.Read()) sb.AppendLine(r.GetValue(0) is byte[] b ? Encoding.UTF8.GetString(b) : r.GetValue(0)?.ToString());
        }
        return sb.ToString();
    }
}
