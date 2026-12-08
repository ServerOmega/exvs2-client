using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Xunit;
using GuestNav = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] One-time fixes to cards saved by earlier builds: the win/loss recount and the battle navigator.
/// Each runs once (marker), backs the database up first, logs one line and never touches ids or keys. Synthetic cards only.</summary>
public class DataFixesTests
{
    private static string Backups(TestServer s) => Path.Combine(s.Dir, "backups");
    private static int BackupCount(TestServer s) => Directory.Exists(Backups(s)) ? Directory.GetFiles(Backups(s), DataFixes.BackupPrefix + "*").Length : 0;

    private static void Ledger(TestServer s, CardRecord card, string kind, Google.Protobuf.IMessage body, bool win, int? mode = null)
    {
        // as an older build left it: a ledger row marked applied
        s.Ctx.Cards.RecordResult(card.CardId, card.Uid, kind, Core.Game.GameService.Canonical(body), DateTimeOffset.UtcNow, mode, win, "local", _ => true);
    }

    private static Request.Types.SaveVsmResult Local(bool win, bool shuffle, uint salt)
    {
        var s = ProtoRequired.Fill(new Request.Types.SaveVsmResult { ShuffleFlag = shuffle });
        s.Result.WinFlag = win; s.Result.PlayerLevelId = salt;     // salt keeps each ledger payload distinct
        return s;
    }

    private static Request.Types.SaveVsmOnResult Online(OnlineMatchingMode mode, bool win, bool shuffle, uint salt)
    {
        var s = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult { ShuffleFlag = shuffle });
        s.Result.WinFlag = win; s.Result.OnlineMatchingMode = mode; s.Result.PlayerLevelId = salt;
        return s;
    }

    private static async Task<(TestServer S, CardRecord Card)> OldCard(int n)
    {
        var s = await TestServer.Start();
        var (_, pilot) = await new FakeCab().Login(s, FakeCard.Make(n));
        var card = s.Ctx.Cards.FindByPilot(pilot)!;
        // forget that the fixes already ran on the empty database, as if this data came from an earlier build
        using (var c = s.Ctx.Db.Open()) { using var d = c.CreateCommand(); d.CommandText = "DELETE FROM meta WHERE key LIKE 'fix.%'"; d.ExecuteNonQuery(); }
        return (s, card);
    }

    [Fact]
    public async Task Recount_moves_old_mapping_results_to_the_current_one_once_with_a_backup()
    {
        var (s, card) = await OldCard(601);
        await using var _s = s;
        // 2 local results never counted; Mix by a solo player (win) and a PUB one (loss) were filed under Shuffle; Class and a paired Mix were right
        Ledger(s, card, "vsm", Local(true, shuffle: true, 1), true);
        Ledger(s, card, "vsm", Local(false, shuffle: false, 2), false);
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmFree, true, shuffle: true, 3), true, (int)OnlineMatchingMode.OmmFree);
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmPub, false, shuffle: true, 4), false, (int)OnlineMatchingMode.OmmPub);
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmClass, true, shuffle: true, 5), true, (int)OnlineMatchingMode.OmmClass);
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmFree, false, shuffle: false, 6), false, (int)OnlineMatchingMode.OmmFree);
        var before = s.Ctx.Cards.Update(card.CardId, c =>
        {
            var p = c.Profile;                                   // what the older build stored for the four online results
            p.TotalWin = 12; p.TotalLose = 9;                    // includes the 4 online results above (3 of them: win, loss, win, loss)
            p.ShuffleWin = 1; p.ShuffleLose = 1;                 // the Mix solo win and the PUB loss
            p.FreeWin = 0; p.FreeLose = 1; p.ClassSoloWin = 1;
            return true;
        });
        var key = s.Ctx.Cards.LeaderboardKeyOf(before);
        var lines = new List<string>();

        DataFixes.RunAll(s.Ctx.Cards, Backups(s), lines.Add);

        var after = s.Ctx.Cards.FindById(card.CardId)!;
        var p = after.Profile;
        Assert.Equal((13u, 10u), (p.TotalWin, p.TotalLose));      // + the 2 local results
        Assert.Equal((1u, 0u), (p.ShuffleWin, p.ShuffleLose));    // PUB loss leaves Shuffle; local solo win joins it
        Assert.Equal((1u, 1u), (p.FreeWin, p.FreeLose));          // Mix solo win moves in
        Assert.Equal((0u, 1u), (p.TeamWin, p.TeamLose));          // local team loss
        Assert.Equal(1u, p.ClassSoloWin);                         // untouched
        Assert.Equal((card.PilotId, card.Uid, key), (after.PilotId, after.Uid, s.Ctx.Cards.LeaderboardKeyOf(after)));
        Assert.Equal(6, s.Ctx.Cards.ResultCount(card.CardId));    // the ledger is untouched
        Assert.Equal(1, BackupCount(s));
        Assert.Contains(lines, l => l.StartsWith("Win/loss recount: 4 earlier match(es) counted correctly on 1 card(s)."));
        Assert.NotNull(s.Ctx.Db.GetMeta(DataFixes.RecountMarker));

        // never twice
        var again = DataFixes.RecountWinLoss(s.Ctx.Cards, Backups(s));
        Assert.False(again.Ran);
        Assert.Equal(p.ToByteArray(), s.Ctx.Cards.FindById(card.CardId)!.Profile.ToByteArray());
        Assert.Equal(1, BackupCount(s));
    }

    [Fact]
    public async Task Recount_with_nothing_to_change_makes_no_backup_and_still_marks_itself_done()
    {
        var (s, card) = await OldCard(602);
        await using var _s = s;
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmClass, true, shuffle: false, 1), true, (int)OnlineMatchingMode.OmmClass);
        var r = DataFixes.RecountWinLoss(s.Ctx.Cards, Backups(s));
        Assert.True(r.Ran);
        Assert.Equal(0, BackupCount(s));
        Assert.NotNull(s.Ctx.Db.GetMeta(DataFixes.RecountMarker));
    }

    [Fact]
    public async Task Recount_never_takes_a_counter_below_zero()
    {
        var (s, card) = await OldCard(603);
        await using var _s = s;
        Ledger(s, card, "vsm-on", Online(OnlineMatchingMode.OmmFree, true, shuffle: true, 1), true, (int)OnlineMatchingMode.OmmFree);
        s.Ctx.Cards.Update(card.CardId, c => { c.Profile.ShuffleWin = 0; return true; });   // e.g. a card whose counters were edited
        DataFixes.RecountWinLoss(s.Ctx.Cards, Backups(s));
        var p = s.Ctx.Cards.FindById(card.CardId)!.Profile;
        Assert.Equal((0u, 1u), (p.ShuffleWin, p.FreeWin));
    }

    [Fact]
    public async Task A_fix_that_fails_half_way_changes_nothing_and_sets_no_marker()
    {
        var (s, card) = await OldCard(604);
        await using var _s = s;
        var (_, pilot2) = await new FakeCab().Login(s, FakeCard.Make(605));
        var other = s.Ctx.Cards.FindByPilot(pilot2)!;
        var changes = new Dictionary<long, Func<CardRecord, bool>>
        {
            [card.CardId] = c => { c.Profile.TotalWin = 99; return true; },
            [other.CardId] = _ => throw new InvalidOperationException("boom"),
        };
        Assert.Throws<InvalidOperationException>(() => s.Ctx.Cards.ApplyOnce("fix.test", changes, n => n.ToString()));
        Assert.Equal(card.Profile.TotalWin, s.Ctx.Cards.FindById(card.CardId)!.Profile.TotalWin);
        Assert.Null(s.Ctx.Db.GetMeta("fix.test"));
    }

    [Fact]
    public async Task Fixes_run_when_the_server_starts_and_only_the_first_time()
    {
        var (s, card) = await OldCard(606);
        Ledger(s, card, "vsm", Local(true, shuffle: true, 1), true);
        var dir = await s.StopKeepData();
        await using (var again = await TestServer.Start(dir: dir))
        {
            Assert.Equal((1u, 1u), (again.Ctx.Cards.FindById(card.CardId)!.Profile.TotalWin, again.Ctx.Cards.FindById(card.CardId)!.Profile.ShuffleWin));
            Assert.Equal(1, BackupCount(again));
            Assert.Contains("Win/loss recount: 1 earlier match(es)", File.ReadAllText(Directory.GetFiles(again.Ctx.LogDir, "*", SearchOption.AllDirectories).First(f => File.ReadAllText(f).Contains("Win/loss recount"))));
            dir = await again.StopKeepData();
        }
        await using var third = await TestServer.Start(dir: dir);
        Assert.Equal(1u, third.Ctx.Cards.FindById(card.CardId)!.Profile.TotalWin);
        Assert.Equal(1, BackupCount(third));
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------ battle navigator

    [Fact]
    public async Task A_card_with_only_a_menu_navigator_gets_it_in_battle_once_and_the_picker_decides_after()
    {
        var (s, card) = await OldCard(607);
        await using var _s = s;
        var (_, p2) = await new FakeCab().Login(s, FakeCard.Make(608));
        var (_, p3) = await new FakeCab().Login(s, FakeCard.Make(609));
        var withBattle = s.Ctx.Cards.FindByPilot(p2)!; var none = s.Ctx.Cards.FindByPilot(p3)!;
        s.Ctx.Cards.Update(card.CardId, c => { c.User.GuestNavs.Add(new GuestNav { GuestNavId = 5, GuestNavSettingFlag = true }); c.User.GuestNavs.Add(new GuestNav { GuestNavId = 6 }); return true; });
        s.Ctx.Cards.Update(withBattle.CardId, c => { c.User.GuestNavs.Add(new GuestNav { GuestNavId = 5, GuestNavSettingFlag = true }); c.User.GuestNavs.Add(new GuestNav { GuestNavId = 6, BattleNavSettingFlag = true }); return true; });
        var lines = new List<string>();

        DataFixes.RunAll(s.Ctx.Cards, Backups(s), lines.Add);

        var navs = s.Ctx.Cards.FindById(card.CardId)!.User.GuestNavs;
        Assert.True(navs.Single(n => n.GuestNavId == 5).BattleNavSettingFlag);
        Assert.False(navs.Single(n => n.GuestNavId == 6).BattleNavSettingFlag);
        var kept = s.Ctx.Cards.FindById(withBattle.CardId)!.User.GuestNavs;
        Assert.False(kept.Single(n => n.GuestNavId == 5).BattleNavSettingFlag);                 // its own choice stays
        Assert.True(kept.Single(n => n.GuestNavId == 6).BattleNavSettingFlag);
        Assert.Empty(s.Ctx.Cards.FindById(none.CardId)!.User.GuestNavs);
        Assert.Contains(lines, l => l.StartsWith("Battle navigator: turned on for 1 card(s)"));
        Assert.Equal(card.PilotId, s.Ctx.Cards.FindById(card.CardId)!.PilotId);

        // the owner picks "no battle navigator" in the editor: a later run never turns it back on
        s.Ctx.Cards.Update(card.CardId, c => { foreach (var n in c.User.GuestNavs) n.BattleNavSettingFlag = false; return true; });
        Assert.False(DataFixes.BattleNavigator(s.Ctx.Cards, Backups(s)).Ran);
        Assert.All(s.Ctx.Cards.FindById(card.CardId)!.User.GuestNavs, n => Assert.False(n.BattleNavSettingFlag));
    }

    [Fact]
    public async Task The_cab_gets_the_battle_navigator_remains_9999_in_the_card_reply_after_the_fix()
    {
        var (s, card) = await OldCard(610);
        await using var _s = s;
        s.Ctx.Cards.Update(card.CardId, c => { c.User.GuestNavs.Add(new GuestNav { GuestNavId = 5, GuestNavSettingFlag = true }); return true; });   // no remains, no battle flag
        DataFixes.RunAll(s.Ctx.Cards, Backups(s), _ => { });
        var sent = (await s.Send(new FakeCab().PreLoad(FakeCard.Make(610)))).PreLoadCard.User.GuestNavs.Single();
        Assert.True(sent.GuestNavSettingFlag && sent.BattleNavSettingFlag);
        Assert.Equal(9999u, sent.GuestNavRemains);
    }
}
