using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Builds a small, synthetic database in the previous card server's observed format (table and column names as seen in
/// an operator's own copy; docs/LEGACY-IMPORT.md). Every value is made up. No real card data is ever in this repo.
/// </summary>
public sealed class LegacyFixture : IDisposable
{
    public string Dir { get; }
    public string DbPath { get; }

    public LegacyFixture()
    {
        Dir = Path.Combine(Path.GetTempPath(), "exvs2-legacy-fixture-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(Dir);
        DbPath = Path.Combine(Dir, "copy-of-old.db");
        Exec("""
            CREATE TABLE exvs2ob_card_profile (Id INTEGER PRIMARY KEY AUTOINCREMENT, UserName TEXT NOT NULL, Gp INTEGER NOT NULL, AccessCode TEXT NOT NULL, ChipId TEXT NOT NULL,
                SessionId TEXT NOT NULL, IsNewCard INTEGER NOT NULL, UploadToken TEXT, LastPlayedAt INTEGER NOT NULL, LastLoginCabinet TEXT, CreateTime TEXT NOT NULL, UpdateTime TEXT NOT NULL);
            CREATE TABLE exvs2ob_battle_win_loss_record (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                TotalWin INTEGER, TotalLose INTEGER, ShuffleWin INTEGER, ShuffleLose INTEGER, TeamWin INTEGER, TeamLose INTEGER, ClassSoloWin INTEGER, ClassSoloLose INTEGER,
                ClassTeamWin INTEGER, ClassTeamLose INTEGER, FesWin INTEGER, FesLose INTEGER, FreeWin INTEGER, FreeLose INTEGER);
            CREATE TABLE exvs2ob_battle_player_level (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                PlayerLevelId INTEGER, PrestigeId INTEGER, PlayerExp INTEGER, LevelMaxDispFlag INTEGER, BadgeExp INTEGER, BadgeId INTEGER);
            CREATE TABLE exvs2ob_battle_solo_class_record (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                ClassId INTEGER, Rate REAL, MaxPosition INTEGER, ClassChangeStatus INTEGER, WeeklyTotalBattleCount INTEGER, WeeklyTotalWinCount INTEGER, TopPointRankEntryCount INTEGER, Grade INTEGER);
            CREATE TABLE exvs2ob_battle_team_class_record (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                ClassId INTEGER, Rate REAL, MaxPosition INTEGER, ClassChangeStatus INTEGER, WeeklyTotalBattleCount INTEGER, WeeklyTotalWinCount INTEGER, TopPointRankEntryCount INTEGER, Grade INTEGER);
            CREATE TABLE exvs2ob_player_profile (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                OpenRecord INTEGER, OpenEchelon INTEGER, OpenSkillpoint INTEGER, FullLoadCardCount INTEGER, ExTutorialDispFlag INTEGER);
            CREATE TABLE exvs2ob_gamepad_setting (Id INTEGER PRIMARY KEY AUTOINCREMENT, AKey INTEGER, BKey INTEGER, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                CommandDispConfig INTEGER, GamePadStyle INTEGER, LbKey INTEGER, LsbKey INTEGER, LtKey INTEGER, RbKey INTEGER, RsbKey INTEGER, RtKey INTEGER, XKey INTEGER, YKey INTEGER);
            CREATE TABLE exvs2ob_ms_usage (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                MstMobileSuitId INTEGER, MsUsedNum INTEGER, CostumeId INTEGER, TriadBuddyPoint INTEGER, SkinId INTEGER);
            CREATE TABLE exvs2ob_ms_pvp_stat (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                MstMobileSuitId INTEGER, TotalBattleCount INTEGER, TotalWinCount INTEGER);
            CREATE TABLE exvs2ob_tag_team_data (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                TeamName TEXT, TeammateCardId INTEGER, OnlineRankPoint INTEGER, EmblemId INTEGER, RemotePartnerName TEXT, RemotePartnerPilotId INTEGER, SharedTagCode TEXT);
            CREATE TABLE exvs2ob_message_setting (MessageSettingId INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id),
                MessagePosition INTEGER, AllowReceiveMessage INTEGER, CommandMessageAutoFlag INTEGER);
            CREATE TABLE exvs2ob_command_message_data (Id INTEGER PRIMARY KEY AUTOINCREMENT, MessageSettingId INTEGER NOT NULL REFERENCES exvs2ob_message_setting(MessageSettingId),
                Mode INTEGER, StartMessageText TEXT, StartMessageId INTEGER, UpMessageText TEXT, UpMessageId INTEGER, DownMessageText TEXT, DownMessageId INTEGER,
                LeftMessageText TEXT, LeftMessageId INTEGER, RightMessageText TEXT, RightMessageId INTEGER, EndMessageText TEXT, EndMessageId INTEGER);
            CREATE TABLE exvs2ob_user_title_setting (UserTitleSettingId INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), RandomTitleFlag INTEGER);
            CREATE TABLE exvs2ob_user_default_title (Id INTEGER PRIMARY KEY AUTOINCREMENT, TitleTextId INTEGER, TitleOrnamentId INTEGER, CustomText TEXT,
                UserTitleSettingId INTEGER NOT NULL REFERENCES exvs2ob_user_title_setting(UserTitleSettingId));
            CREATE TABLE exvs2ob_battle_history (Id INTEGER PRIMARY KEY AUTOINCREMENT, CardId INTEGER NOT NULL REFERENCES exvs2ob_card_profile(Id), BattleMode TEXT NOT NULL,
                IsWin INTEGER NOT NULL, PlayedAt INTEGER NOT NULL, ElapsedSeconds INTEGER, StageId INTEGER, Score INTEGER, GivenDamage INTEGER, CreateTime TEXT, UpdateTime TEXT);
            CREATE TABLE exvs2ob_battle_self (Id INTEGER PRIMARY KEY AUTOINCREMENT, BattleHistoryId INTEGER NOT NULL REFERENCES exvs2ob_battle_history(Id), CardId INTEGER, PlayerName TEXT, MobileSuitId INTEGER);
            CREATE TABLE exvs2ob_battle_ally (Id INTEGER PRIMARY KEY AUTOINCREMENT, BattleHistoryId INTEGER NOT NULL REFERENCES exvs2ob_battle_history(Id), CardId INTEGER, PlayerName TEXT, MobileSuitId INTEGER);
            CREATE TABLE exvs2ob_battle_target (Id INTEGER PRIMARY KEY AUTOINCREMENT, BattleHistoryId INTEGER NOT NULL REFERENCES exvs2ob_battle_history(Id), CardId INTEGER, PlayerName TEXT, MobileSuitId INTEGER);
            CREATE TABLE exvs2ob_battle_action_log (Id INTEGER PRIMARY KEY AUTOINCREMENT, BattleHistoryId INTEGER NOT NULL REFERENCES exvs2ob_battle_history(Id), CardId INTEGER, FrameTime INTEGER, ActionType INTEGER);
            CREATE TABLE exvs2ob_invalid_visit (Id INTEGER PRIMARY KEY AUTOINCREMENT, Token TEXT, Ip TEXT);
            """);
    }

    /// <summary>Adds a card with made-up stats and history. Returns its local id.</summary>
    public long AddCard(FakeCard card, string name, int wins, int losses, int battles, string? accessCodeOverride = null)
    {
        Exec($"INSERT INTO exvs2ob_card_profile(UserName, Gp, AccessCode, ChipId, SessionId, IsNewCard, UploadToken, LastPlayedAt, LastLoginCabinet, CreateTime, UpdateTime) " +
             $"VALUES('{name}', 1234, '{accessCodeOverride ?? card.AccessCode}', '{card.ChipId}', 'FAKESESSION', 0, 'FAKEUPLOADTOKEN', 1763400000, 'FAKEPCB99999', '2026-01-01', '2026-01-01')");
        long id = Scalar("SELECT max(Id) FROM exvs2ob_card_profile");
        Exec($"INSERT INTO exvs2ob_battle_win_loss_record(CardId,TotalWin,TotalLose,ShuffleWin,ShuffleLose,TeamWin,TeamLose,ClassSoloWin,ClassSoloLose,ClassTeamWin,ClassTeamLose,FesWin,FesLose,FreeWin,FreeLose) " +
             $"VALUES({id},{wins},{losses},1,2,3,4,5,6,7,8,9,10,11,12)");
        Exec($"INSERT INTO exvs2ob_battle_player_level(CardId,PlayerLevelId,PrestigeId,PlayerExp,LevelMaxDispFlag,BadgeExp,BadgeId) VALUES({id},7,2,345,0,40,3)");
        Exec($"INSERT INTO exvs2ob_battle_solo_class_record(CardId,ClassId,Rate,MaxPosition,ClassChangeStatus,WeeklyTotalBattleCount,WeeklyTotalWinCount,TopPointRankEntryCount,Grade) VALUES({id},3,1612.5,9,1,4,2,6,2)");
        Exec($"INSERT INTO exvs2ob_battle_team_class_record(CardId,ClassId,Rate,MaxPosition,ClassChangeStatus,WeeklyTotalBattleCount,WeeklyTotalWinCount,TopPointRankEntryCount,Grade) VALUES({id},2,1488.25,0,0,0,0,0,1)");
        Exec($"INSERT INTO exvs2ob_player_profile(CardId,OpenRecord,OpenEchelon,OpenSkillpoint,FullLoadCardCount,ExTutorialDispFlag) VALUES({id},2,1,0,5,1)");
        Exec($"INSERT INTO exvs2ob_gamepad_setting(CardId,AKey,BKey,CommandDispConfig,GamePadStyle,LbKey,LsbKey,LtKey,RbKey,RsbKey,RtKey,XKey,YKey) VALUES({id},1,2,1,4,5,6,7,8,9,10,11,12)");
        Exec($"INSERT INTO exvs2ob_ms_usage(CardId,MstMobileSuitId,MsUsedNum,CostumeId,TriadBuddyPoint,SkinId) VALUES({id},1101,15,2,0,0),({id},2202,3,0,1,5)");
        Exec($"INSERT INTO exvs2ob_ms_pvp_stat(CardId,MstMobileSuitId,TotalBattleCount,TotalWinCount) VALUES({id},1101,15,9)");
        Exec($"INSERT INTO exvs2ob_tag_team_data(CardId,TeamName,TeammateCardId,OnlineRankPoint,EmblemId,RemotePartnerName,RemotePartnerPilotId,SharedTagCode) " +
             $"VALUES({id},'TEAM A',0,9999,8,'PARTNER',2000004,'FAKECODE'),({id},'TEAM B',99,10,1,NULL,0,NULL)");
        Exec($"INSERT INTO exvs2ob_message_setting(CardId,MessagePosition,AllowReceiveMessage,CommandMessageAutoFlag) VALUES({id},1,1,1)");
        long ms = Scalar("SELECT max(MessageSettingId) FROM exvs2ob_message_setting");
        Exec($"INSERT INTO exvs2ob_command_message_data(MessageSettingId,Mode,StartMessageText,StartMessageId,UpMessageText,UpMessageId,DownMessageText,DownMessageId,LeftMessageText,LeftMessageId,RightMessageText,RightMessageId,EndMessageText,EndMessageId) " +
             $"VALUES({ms},0,'GO',1,'UP',2,'DN',3,'LT',4,'RT',5,'GG',6),({ms},1,'T',1,'',0,'',0,'',0,'',0,'',0),({ms},2,'I',1,'',0,'',0,'',0,'',0,'',0)");
        Exec($"INSERT INTO exvs2ob_user_title_setting(CardId,RandomTitleFlag) VALUES({id},0)");
        long ts = Scalar("SELECT max(UserTitleSettingId) FROM exvs2ob_user_title_setting");
        Exec($"INSERT INTO exvs2ob_user_default_title(TitleTextId,TitleOrnamentId,CustomText,UserTitleSettingId) VALUES(77,3,'HELLO',{ts})");
        for (int b = 0; b < battles; b++)
        {
            Exec($"INSERT INTO exvs2ob_battle_history(CardId,BattleMode,IsWin,PlayedAt,ElapsedSeconds,StageId,Score,GivenDamage,CreateTime,UpdateTime) " +
                 $"VALUES({id},'{(b % 2 == 0 ? "ClassMatchSolo" : "FreeTeam")}',{b % 2},{1763300000 + b * 600},120,3,1000,500,'x','x')");
            long h = Scalar("SELECT max(Id) FROM exvs2ob_battle_history");
            Exec($"INSERT INTO exvs2ob_battle_self(BattleHistoryId,CardId,PlayerName,MobileSuitId) VALUES({h},{id},'{name}',1101)");
            Exec($"INSERT INTO exvs2ob_battle_ally(BattleHistoryId,CardId,PlayerName,MobileSuitId) VALUES({h},1000009,'ALLY',2202)");
            Exec($"INSERT INTO exvs2ob_battle_target(BattleHistoryId,CardId,PlayerName,MobileSuitId) VALUES({h},2000001,'FOE1',3303),({h},2000002,'FOE2',4404)");
            Exec($"INSERT INTO exvs2ob_battle_action_log(BattleHistoryId,CardId,FrameTime,ActionType) VALUES({h},{id},100,1),({h},{id},200,2)");
        }
        return id;
    }

    public void Exec(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public long Scalar(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
