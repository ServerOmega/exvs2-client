using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// Applies a saved result to the card's player block (what PreLoadCard / LoadCard send back). Only fields whose
/// meaning is clear from the game schema are touched; counters and high scores never go down, and a retried result is
/// not applied twice (the ledger's idempotency key). Win/loss counters follow the previous card server: online results
/// count in the totals and in Class (solo/team), Fes or Free (Mix); local versus counts in the totals and Shuffle or Team.
/// </summary>
public static class ResultApplier
{
    /// <summary>The game sends times as Unix seconds or milliseconds depending on the field; both are accepted.</summary>
    public static DateTimeOffset Time(ulong value, DateTimeOffset fallback)
    {
        if (value == 0) return fallback;
        try
        {
            return value > 100_000_000_000UL
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)value)
                : DateTimeOffset.FromUnixTimeSeconds((long)value);
        }
        catch (ArgumentOutOfRangeException) { return fallback; }
    }

    /// <param name="progression">[2026-11-25 class-rank] Non-null only while class promotion/demotion is on
    /// (<see cref="ClassProgression"/>); null keeps the class result exactly as the cab sent it.</param>
    public static bool ApplyOnline(CardRecord card, Request.Types.SaveVsmOnResult save, DateTimeOffset playedAt, ClassProgression.Context? progression = null)
    {
        var r = save.Result;
        if (r is null) return false;
        var p = card.Profile;
        bool win = r.WinFlag;
        Count(p, win, total: true);
        switch (r.OnlineMatchingMode)
        {
            case OnlineMatchingMode.OmmClass:
                bool team = ClassRank.IsTeam(save);   // [2026-11-25 class-rank] shuffle_flag, not tag_team_id
                if (team) { if (win) p.ClassTeamWin++; else p.ClassTeamLose++; }
                else { if (win) p.ClassSoloWin++; else p.ClassSoloLose++; }
                if (progression is not null)
                    ClassProgression.Apply(card, team, win, r.ClassMatchResult, playedAt, progression);
                else if (r.ClassMatchResult is { } cm)
                {
                    // the cab computes class / rate / grade; keep what it sent, but never store an implausible rate, a
                    // class outside 1-4 or the grade 0 every cab reports (0 = not reported, see ClassRank)
                    if (team)
                    {
                        if (cm.ClassIdTeam is >= ClassRank.MinClass and <= ClassRank.MaxClass) p.ClassIdTeam = cm.ClassIdTeam;
                        if (ClassRank.PlausibleRate(cm.AfterRate)) p.RateTeam = cm.AfterRate;
                        if (cm.GradeId is >= ClassRank.BestGrade and <= ClassRank.WorstGrade) p.GradeTeam = cm.GradeId;
                    }
                    else
                    {
                        if (cm.ClassIdSolo is >= ClassRank.MinClass and <= ClassRank.MaxClass) p.ClassIdSolo = cm.ClassIdSolo;
                        if (ClassRank.PlausibleRate(cm.AfterRate)) p.RateSolo = cm.AfterRate;
                        if (cm.GradeId is >= ClassRank.BestGrade and <= ClassRank.WorstGrade) p.GradeSolo = cm.GradeId;
                    }
                }
                break;
            case OnlineMatchingMode.OmmFes:
                if (win) p.FesWin++; else p.FesLose++;
                break;
            case OnlineMatchingMode.OmmFree:
                // [2026-12-07 win-loss] Mix (Free) counts in Free whether the player came alone or as a pair, like the previous
                // card server; the Mix board reads these counters
                if (win) p.FreeWin++; else p.FreeLose++;
                break;
            default:
                // other online modes count in the totals only (previous card server)
                break;
        }
        AddLevel(p, r.LevelId, r.PlayerLevelId, r.LevelExp);
        // [2026-12-08 ranks-badges] points first, then the badge the game reports (it decides rank up / down itself)
        AddBadge(card, r.ObtainedBadgePoint);
        ReportedBadge(card, r.BadgeId);
        UsedSuit(card, r.MstMobileSuitId);
        Navi(card, r.GuestNavId, r.GuestNavFamiliarity);
        QuickStart(card, r.QuickStartInfo);
        Played(card, playedAt);
        return true;
    }

    public static bool ApplyOffline(CardRecord card, Request.Types.SaveVsmResult save, DateTimeOffset playedAt)
    {
        var r = save.Result;
        if (r is null) return false;
        // [2026-12-07 win-loss] local versus counts in the totals and in Shuffle (shuffle_flag) or Team, like the previous
        // card server
        var p = card.Profile;
        Count(p, r.WinFlag, total: true);
        if (save.ShuffleFlag) { if (r.WinFlag) p.ShuffleWin++; else p.ShuffleLose++; }
        else { if (r.WinFlag) p.TeamWin++; else p.TeamLose++; }
        AddLevel(card.Profile, r.LevelId, r.PlayerLevelId, r.LevelExp);
        UsedSuit(card, r.MstMobileSuitId);
        Navi(card, r.GuestNavId, r.GuestNavFamiliarity);
        QuickStart(card, r.QuickStartInfo);
        Played(card, playedAt);
        return true;
    }

    /// <summary>CPU / triad (SaveVsc). Level, navi familiarity, suit use and badge points are taken from the result;
    /// GP is left alone (the request has no GP field). Course scores that are not in this message live on card_play_data.</summary>
    public static bool ApplyVsc(CardRecord card, Request.Types.SaveVscResult save, DateTimeOffset playedAt)
    {
        var r = save.Result;
        if (r is null) return false;
        AddLevel(card.Profile, r.LevelId, r.PlayerLevelId, r.LevelExp);
        UsedSuit(card, r.MstMobileSuitId);
        Navi(card, r.GuestNavId, r.GuestNavFamiliarity);
        AddBadge(card, r.ObtainedBadgePoint);
        QuickStart(card, r.QuickStartInfo);
        Played(card, playedAt);
        return true;
    }

    /// <summary>Training menu (SaveVst). Last-used training settings are stored; this is not a win/loss stat.</summary>
    public static bool ApplyVst(CardRecord card, Request.Types.SaveVstResult save, DateTimeOffset playedAt)
    {
        var pd = Pilot(card);
        var t = pd.Training ??= new Response.Types.LoadCard.Types.PilotDataGroup.Types.TrainingSettingGroup();
        if (save.HasLastMobileSuitId && save.LastMobileSuitId != 0) t.MstMobileSuitId = save.LastMobileSuitId;
        if (save.HasLastBurstType) t.BurstType = save.LastBurstType;
        if (save.HasCpuLevel) t.CpuLevel = save.CpuLevel;
        if (save.HasExBurstGauge) t.ExBurstGauge = save.ExBurstGauge;
        if (save.HasDamageDisplay) t.DamageDisplay = save.DamageDisplay;
        if (save.HasCpuAutoGuard) t.CpuAutoGuard = save.CpuAutoGuard;
        if (save.HasCommandGuideDisplay) t.CommandGuideDisplay = save.CommandGuideDisplay;
        if (save.HasArmor) t.Armor = save.Armor;
        if (save.HasCpuAutoHeal) t.CpuAutoHeal = save.CpuAutoHeal;
        if (save.HasExOverLimit) t.ExOverLimit = save.ExOverLimit;
        if (save.HasFastReload) t.FastReload = save.FastReload;
        RaiseLevel(card.Profile, save.PlayerLevelId, 0);
        if (save.HasLastMobileSuitId) UsedSuit(card, save.LastMobileSuitId);
        else if (save.Result is { } r) UsedSuit(card, r.MyMobileSuitId);
        QuickStart(card, save.QuickStartInfo);
        Played(card, playedAt);
        return true;
    }

    /// <summary>Practice course. Per-scene and course high scores only rise.</summary>
    public static bool ApplyPractice(CardRecord card, Request.Types.SavePracticeResult save, DateTimeOffset playedAt)
    {
        var r = save.Result;
        if (r is null) return false;
        AddLevel(card.Profile, r.LevelId, r.PlayerLevelId, r.LevelExp);
        UsedSuit(card, r.MstMobileSuitId);
        Navi(card, r.GuestNavId, r.GuestNavFamiliarity);
        var pr = Pilot(card).PracticeInfo ??= new Response.Types.LoadCard.Types.PilotDataGroup.Types.PracticeGroup();
        QuickStart(card, r.QuickStartInfo);
        RaiseScene(pr, r.SceneSeq, r.SceneScore);
        if (r.HasCourseScore && r.CourseScore > pr.CourseScore)
        {
            pr.CourseScore = r.CourseScore;
            if (r.HasTotalGivenDamage) pr.GiveDamage = r.TotalGivenDamage;
            if (r.HasTotalDefeatNum) pr.DefeatNum = r.TotalDefeatNum;
            if (r.HasTotalExBurst) pr.ExBurst = r.TotalExBurst;
            if (r.HasTotalRockedOn) pr.RockedOnNum = r.TotalRockedOn;
            if (r.HasTotalTakenDamage) pr.TakenDamage = r.TotalTakenDamage;
            if (r.HasAllSFlag) pr.AllSFlag = r.AllSFlag;
        }
        Played(card, playedAt);
        return true;
    }

    /// <summary>Route / stage battle. Best clear time is the lowest non-zero; best score is the highest, kept per
    /// difficulty (any difficulty the game sends). Continue data is replaced when the result carries save_data_info, and
    /// cleared on a final-stage clear or when the result has none.</summary>
    public static bool ApplyStage(CardRecord card, Request.Types.SaveStageResult save, DateTimeOffset playedAt)
    {
        var r = save.Result;
        if (r is null) return false;
        UsedSuit(card, r.MstMobileSuitId);
        var pd = Pilot(card);
        var info = pd.HighScoreInfo.FirstOrDefault(x => x.Difficulty == r.Difficulty);
        if (info is null) { info = new Response.Types.LoadCard.Types.PilotDataGroup.Types.HighScoreInfo { Difficulty = r.Difficulty }; pd.HighScoreInfo.Add(info); }
        if (r.StageClearFlag)
        {
            var time = r.HasStageClearTime ? r.StageClearTime : 0;
            var score = r.HasStageClearScore ? r.StageClearScore : r.Score;
            switch (r.StageNum)
            {
                case 1: BestStage(ref time, score, () => info.ClearTime1, v => info.ClearTime1 = v, () => info.ClearScore1, v => info.ClearScore1 = v); break;
                case 2: BestStage(ref time, score, () => info.ClearTime2, v => info.ClearTime2 = v, () => info.ClearScore2, v => info.ClearScore2 = v); break;
                case 3: BestStage(ref time, score, () => info.ClearTime3, v => info.ClearTime3 = v, () => info.ClearScore3, v => info.ClearScore3 = v); break;
            }
        }
        if (r.HasTotalClearTime) info.TotalClearTime = BestTime(info.TotalClearTime, r.TotalClearTime);
        if (r.HasTotalClearScore && r.TotalClearScore > info.TotalClearScore) info.TotalClearScore = r.TotalClearScore;
        var mu = card.LoadCard.MobileUserGroup ??= new Response.Types.LoadCard.Types.MobileUserGroup();
        // [2026-12-08 ranks-badges] like Server-Infinite 1.13.3 (SaveStageResultCommandHandler): a stage result without
        // save_data_info means the route ended (finished or given up), so there is nothing to continue
        if ((r.HasFinalStageClearFlag && r.FinalStageClearFlag) || r.SaveDataInfo is null) mu.SaveDataInfo = null;
        else if (r.SaveDataInfo is { } sdi)
        {
            var ctn = new Response.Types.LoadCard.Types.MobileUserGroup.Types.SaveDataInfo
            {
                PatternId = sdi.PatternId, Difficulty = sdi.Difficulty, StageNum = sdi.StageNum,
                BossId1 = sdi.BossId1, MaxGauge = sdi.MaxGauge, CurrentGauge = r.AfterGauge, MstMobileSuitId = r.MstMobileSuitId,
                SaveDataUrl = mu.SaveDataInfo?.SaveDataUrl ?? "",
            };
            if (sdi.HasBossId2) ctn.BossId2 = sdi.BossId2;
            ctn.CustomChipIds.AddRange(sdi.CustomChipIds);
            mu.SaveDataInfo = ctn;
        }
        Played(card, playedAt);
        return true;
    }

    /// <summary>Tournament versus (SaveVsmTo). Level, navi and suit use are applied; online win/loss counters are not
    /// (this is not a ranked or free online match).</summary>
    public static bool ApplyVsmTo(CardRecord card, Request.Types.SaveVsmToResult save, DateTimeOffset playedAt)
    {
        var r = save.Result;
        if (r is null) return false;
        RaiseLevel(card.Profile, r.PlayerLevelId, 0);
        UsedSuit(card, r.MstMobileSuitId);
        Navi(card, r.GuestNavId, r.GuestNavFamiliarity);
        Played(card, playedAt);
        return true;
    }

    /// <summary>[2026-12-07] Each favorite suit's use count is the card's sortie count on that suit (LoadCard ms_skills), like
    /// the previous card server, so a favorite added later still shows the suit's real count. A suit with no sorties
    /// keeps the count it has.</summary>
    public static void SyncFavoriteUseCounts(CardRecord card, Response.Types.PreLoadCard.Types.MobileUserGroup? user)
    {
        if (user is null || card.LoadCard.PilotDataGroup is not { } pd) return;
        var used = pd.MsSkills.GroupBy(x => x.MstMobileSuitId).ToDictionary(g => g.Key, g => g.Max(x => x.MsUsedNum));
        foreach (var f in user.FavoriteMobileSuits)
            if (used.TryGetValue(f.MstMobileSuitId, out var n)) f.MsUsedNum = n;
    }

    /// <summary>One more sortie with this mobile suit: LoadCard's ms_skills use count (the old DB's ms_usage), and the
    /// favourite entry's count when the card has that suit as a favourite. Unknown suit id 0 is ignored.</summary>
    internal static void UsedSuit(CardRecord card, uint ms)
    {
        if (ms == 0) return;
        var pd = Pilot(card);
        var e = pd.MsSkills.FirstOrDefault(x => x.MstMobileSuitId == ms);
        if (e is null) pd.MsSkills.Add(e = new Response.Types.LoadCard.Types.PilotDataGroup.Types.MSSkillGroup { MstMobileSuitId = ms });
        e.MsUsedNum++;
        if (card.User?.FavoriteMobileSuits.FirstOrDefault(f => f.MstMobileSuitId == ms) is { } fav) fav.MsUsedNum++;
    }

    /// <summary>
    /// [2026-11-24 leaderboard-fix] A result's player level: <paramref name="before"/> is the level the cab started the
    /// play at (level_id), <paramref name="after"/> the level after it (player_level_id) and <paramref name="gained"/> the
    /// experience this play earned (level_exp). level_exp is an increment, not a total: a real cab sends 10 after every
    /// online match while the level stays the same (seen on the PC, 311 results), and the old server adds it
    /// (SavePlayerLevelCommand). Treating it as a total kept every card at level 1 / exp 10 and tied the level board.
    /// Same level: exp += gained. Level changed: the new level with exp 0 (the old server's rule). A result that is
    /// behind the card (after lower than the card's level and not started from it) changes nothing. A result without
    /// level_id (0, older payloads and tests) keeps the earlier raise-only rule.
    /// </summary>
    internal static void AddLevel(Response.Types.PreLoadCard.Types.LoadPlayer p, uint before, uint after, uint gained)
    {
        if (after == 0) return;
        if (before == 0) { RaiseLevel(p, after, gained); return; }
        if (before == after)
        {
            if (after < p.PlayerLevelId) return;
            if (after > p.PlayerLevelId) { p.PlayerLevelId = after; p.PlayerExp = 0; }
            p.PlayerExp = (uint)Math.Min(uint.MaxValue, (ulong)p.PlayerExp + gained);
            return;
        }
        if (after > p.PlayerLevelId || before == p.PlayerLevelId) { p.PlayerLevelId = after; p.PlayerExp = 0; }
    }

    internal static void RaiseLevel(Response.Types.PreLoadCard.Types.LoadPlayer p, uint levelId, uint exp)
    {
        if (levelId == 0) return;
        if (levelId > p.PlayerLevelId) { p.PlayerLevelId = levelId; if (exp != 0) p.PlayerExp = exp; }
        else if (levelId == p.PlayerLevelId && exp > p.PlayerExp) p.PlayerExp = exp;
    }

    /// <summary>
    /// [2026-12-07 quick start] The Quick Start choices the result carries (mode, rule, team type, suits, bursts, stage) are kept
    /// on the card and sent back in LoadCard, like the previous card server. A result without them
    /// changes nothing; when the second suit or burst is left out, the stored one is kept.
    /// </summary>
    internal static void QuickStart(CardRecord card, QuickStartInfo? info)
    {
        if (info is null) return;
        var mu = card.LoadCard.MobileUserGroup ??= new Response.Types.LoadCard.Types.MobileUserGroup();
        var q = mu.QuickStartInfo ??= new Response.Types.LoadCard.Types.MobileUserGroup.Types.QuickStartInfo();
        q.GameMode = info.GameMode;
        if (info.HasRuleType) q.RuleType = info.RuleType; else q.ClearRuleType();
        q.TeamType = info.TeamType;
        q.MstMobileSuitId0 = info.MstMobileSuitId0;
        q.BurstType0 = info.BurstType0;
        if (info.HasMstMobileSuitId1) q.MstMobileSuitId1 = info.MstMobileSuitId1;
        else if (!q.HasMstMobileSuitId1) q.MstMobileSuitId1 = 0;
        if (info.HasBurstType1) q.BurstType1 = info.BurstType1;
        else if (!q.HasBurstType1) q.BurstType1 = 0;
        q.StageId = info.StageId;
    }

    internal static void Navi(CardRecord card, uint id, uint familiarity)
    {
        if (id == 0) return;
        var n = card.User.GuestNavs.FirstOrDefault(x => x.GuestNavId == id);
        if (n is null)
        {
            // [2026-12-07 navigators] remains as the previous card server stored it for a new navigator row
            n = new Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup { GuestNavId = id, NewCostumeFlag = false, GuestNavRemains = CardDefaults.NavigatorRemains };
            card.User.GuestNavs.Add(n);
        }
        // [2026-12-07 navigators] guest_nav_familiarity is what this play earned, added to the navigator like the previous card
        // server did (familiarity += increment). A resent result is not applied twice (the result ledger).
        n.GuestNavFamiliarity = (uint)Math.Min(uint.MaxValue, (ulong)n.GuestNavFamiliarity + familiarity);
    }

    /// <summary>
    /// [2026-12-08 ranks-badges] Badge points (VS. Route Battle rank, PreLoadCard badge_exp, a signed number). The game
    /// sends obtained_badge_point (SaveVscResult / SaveVsmOnResult) as a signed change that is negative after a loss, and
    /// reads badge_exp back the same way, so the total may go below zero; it is only kept inside the int range. Matches
    /// the Server-Infinite 1.13.3 card server (SaveBadgeCommand), whose shipped settings never reset the points.
    /// </summary>
    internal static void AddBadge(CardRecord card, int points)
    {
        if (points == 0 || card.User is not { } u) return;
        u.BadgeExp = (int)Math.Clamp((long)u.BadgeExp + points, int.MinValue, int.MaxValue);
    }

    /// <summary>
    /// [2026-12-08 ranks-badges] The badge the game reports after a play (SaveVsmOnResult badge_id, and
    /// SaveUserPlayResearchData badge_id after every play, Route Battle included). The game decides rank up and down
    /// itself; the server only keeps what it reports, the way Server-Infinite 1.13.3 does. False when nothing changed.
    /// </summary>
    public static bool ReportedBadge(CardRecord card, uint badgeId)
    {
        // no badge (0) changes nothing, as on release/next-20261208 (a report without a badge never clears one)
        if (card.User is not { } u || badgeId == 0 || u.BadgeId == badgeId || badgeId > MaxBadgeId) return false;
        u.BadgeId = badgeId;
        return true;
    }

    /// <summary>Highest badge number kept (the game's badge pictures run 0..53; this leaves room for later ones).</summary>
    public const uint MaxBadgeId = 65_535;

    private static void Count(Response.Types.PreLoadCard.Types.LoadPlayer p, bool win, bool total)
    {
        if (!total) return;
        if (win) p.TotalWin++; else p.TotalLose++;
    }

    internal static void Played(CardRecord card, DateTimeOffset at)
    {
        if (card.LastPlayedAt is null || at > card.LastPlayedAt) card.LastPlayedAt = at;
        card.Profile.LastPlayedAt = (ulong)card.LastPlayedAt.Value.ToUnixTimeSeconds();
    }

    private static Response.Types.LoadCard.Types.PilotDataGroup Pilot(CardRecord card) =>
        card.LoadCard.PilotDataGroup ??= new Response.Types.LoadCard.Types.PilotDataGroup();

    private static void RaiseScene(Response.Types.LoadCard.Types.PilotDataGroup.Types.PracticeGroup pr, uint seq, uint score)
    {
        if (score == 0) return;
        switch (seq)
        {
            case 1: if (score > pr.HighscoreScene1) pr.HighscoreScene1 = score; break;
            case 2: if (score > pr.HighscoreScene2) pr.HighscoreScene2 = score; break;
            case 3: if (score > pr.HighscoreScene3) pr.HighscoreScene3 = score; break;
            case 4: if (score > pr.HighscoreScene4) pr.HighscoreScene4 = score; break;
            case 5: if (score > pr.HighscoreScene5) pr.HighscoreScene5 = score; break;
            case 6: if (score > pr.HighscoreScene6) pr.HighscoreScene6 = score; break;
        }
    }

    private static void BestStage(ref uint time, uint score, Func<uint> getTime, Action<uint> setTime, Func<uint> getScore, Action<uint> setScore)
    {
        setTime(BestTime(getTime(), time));
        if (score > getScore()) setScore(score);
    }

    internal static uint BestTime(uint current, uint candidate)
    {
        if (candidate == 0) return current;
        if (current == 0 || candidate < current) return candidate;
        return current;
    }
}
