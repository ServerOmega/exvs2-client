using Exvs2.CardServer.Protocol.Game;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-11-25 class-rank] Class match G (solo / team) rules shared by the card, the history, result claims and the
/// leaderboards, so every place agrees on which board a result belongs to and what grade a rate means.
///
/// Solo or team: the game's <c>shuffle_flag</c>. On the PC's 283 real class results (cardserver.db copy of 2026-11-24)
/// every result with shuffle_flag false started from the card's TEAM rate (before_rate 1500 while the solo rate was
/// 1796), with or without a tag_team_id; every result with shuffle_flag true continued the solo chain. The earlier rule
/// (team only when tag_team_id is set) wrote 9 team results onto the solo rate. Server-Infinite's matchmaker uses
/// shuffle_flag too (SaveVsmOnResultCommandHandler.SaveClassMatchResult).
///
/// Grade: the cabs report class_match_result.grade_id 0 every time, so a stored grade of 0 means "not reported". The
/// grade shown is then the one the LoadClassMatch grade_thresholds this Client sends the cabs give for the rate (the
/// same table the game reads). Nothing here writes a grade onto the card: what the cab reads back stays what it sent.
/// </summary>
public static class ClassRank
{
    public const uint SoloTeamType = 0, TeamTeamType = 1;
    public const uint MinClass = 1, MaxClass = 4, BestGrade = 1, WorstGrade = 10;

    /// <summary>True when this class result counts on the team board (shuffle_flag false).</summary>
    public static bool IsTeam(Request.Types.SaveVsmOnResult save) => !save.ShuffleFlag;

    /// <summary>The grade the thresholds give for <paramref name="rate"/> in this class (0 = no table row).</summary>
    public static uint GradeFromRate(IEnumerable<Threshold>? table, bool team, uint classId, float rate)
    {
        if (table is null || classId is < MinClass or > MaxClass || !float.IsFinite(rate)) return 0;
        var type = team ? TeamTeamType : SoloTeamType;
        foreach (var t in table)
        {
            if (t.TeamType != type || t.ClassId != classId || t.GradeId is < BestGrade or > WorstGrade) continue;
            // whole-number bands (1500..1599); a fractional rate between two bands belongs to the lower one
            if (rate >= t.MinRate && rate < (double)t.MaxRate + 1) return t.GradeId;
        }
        return 0;
    }

    /// <summary>The grade to show: the card's own when the cab reported one (1–10), else the one for its rate.</summary>
    public static uint Shown(uint stored, IEnumerable<Threshold>? table, bool team, uint classId, float rate) =>
        classId is < MinClass or > MaxClass ? 0
        : stored is >= BestGrade and <= WorstGrade ? stored
        : GradeFromRate(table, team, classId, rate);

    /// <summary>A plausible after_rate (finite, 0..100000), as Server-Infinite checks it.</summary>
    public static bool PlausibleRate(float rate) => float.IsFinite(rate) && rate >= 0f && rate <= 100_000f;
}
