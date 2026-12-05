using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Protocol.Game;
using Threshold = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassGradeThreshold;
using ChangeRate = Exvs2.CardServer.Protocol.Game.Response.Types.LoadClassMatch.Types.ClassChangeInitialRate;
using ClassMatchResult = Exvs2.CardServer.Protocol.Game.Request.Types.SaveVsmOnResult.Types.PlayResultGroup.Types.ClassMatchResult;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-11-25 class-rank, EXV-44] Optional server-side class promotion / demotion for Class Match G
/// (<c>cards.classProgression</c> / the Client's "Class promotion and demotion" setting, OFF by default). When off, nothing
/// here runs and a class result is stored exactly as before (<see cref="ResultApplier.ApplyOnline"/>).
///
/// Why: the cabs never change class themselves on this network (283 real class results: every one reported the class
/// it loaded, grade 0), so without this every card stays in its starting class forever.
///
/// Rules (official IB site: 4 classes, grades 10 -> 1 inside a class, solo and team separate, Pilot solo-only, Extreme
/// resets each 2-month season; the numbers marked ASSUMPTION are not published and are conservative defaults):
/// <list type="bullet">
/// <item>Board = shuffle_flag (<see cref="ClassRank.IsTeam"/>), never the team id. Solo floor Pilot (1), team floor
/// Valiant (2), top Extreme (4).</item>
/// <item>The server owns the class while this is on: a class the cab reports is only taken when the card has none yet.
/// The rate is the cab's after_rate; when the cab started from a stale chain (it reported a different class than the
/// card holds, e.g. it hadn't re-read the card after a change), only its gain (after - before) is added.</item>
/// <item>Promotion (after a WIN, below Extreme): the rate reaches one full grade band above the start of grade 1
/// (ASSUMPTION: "finished grade 1"; with the usual 100-point bands, grade 1 starting at 1900 -> 2000).</item>
/// <item>Express promotion (after a WIN, below Extreme): 20+ class matches on that board in the current week (Monday 00:00
/// in the server's time zone) since the last class change, with a 70%+ win rate.</item>
/// <item>Demotion (after a LOSS, above the floor): the rate falls one full band below the top of grade 10 (ASSUMPTION:
/// "fell out of grade 10"; usual bands -> below 1000), and not within <see cref="DemotionGraceMatches"/> class matches
/// of the last class change or season reset (ASSUMPTION: protection so a promoted card can't bounce straight back).</item>
/// <item>New rate after a change: the LoadClassMatch class_change_initial_rate row of the NEW class (up_default_rate on
/// promotion, down_default_rate on demotion; ASSUMPTION about which row applies), else initial_rate.</item>
/// <item>Extreme season reset: seasons are 2-month blocks (Jan-Feb, Mar-Apr, ... in the server's time zone; ASSUMPTION
/// on the block edges). The first Extreme class match of a new season sets the rate to the middle of grade 10.</item>
/// <item>Grade ∞ (Extreme only) is not modelled. The grade itself is never written: the cab computes it from the rate.</item>
/// </list>
/// Only results the cab saves change a class (no operator or owner edits here). Express counters and the season start
/// from the first class match played with the setting on; nothing is recounted from older results.
/// </summary>
public static class ClassProgression
{
    public const int ExpressMinMatches = 20;
    public const int ExpressMinWinPercent = 70;
    public const int DemotionGraceMatches = 5;
    private const uint FallbackBand = 100;

    /// <summary>What the server needs from LoadClassMatch (the same tables the cabs get) and its time zone.</summary>
    public sealed record Context(IReadOnlyList<Threshold> Grades, IReadOnlyList<ChangeRate> ChangeRates, uint InitialRate, TimeZoneInfo Zone);

    public enum Change { None, Promoted, ExpressPromoted, Demoted, SeasonReset }

    /// <summary>Per-card progress, kept beside the card (meta table, key <see cref="MetaKey"/>), never sent to a cab.</summary>
    public sealed class State
    {
        public Board Solo { get; set; } = new();
        public Board Team { get; set; } = new();
    }

    public sealed class Board
    {
        /// <summary>Season key (year * 6 + 2-month block), 0 = none yet.</summary>
        public int Season { get; set; }
        /// <summary>Unix seconds of the Monday 00:00 that starts the counted week.</summary>
        public long WeekStart { get; set; }
        public int WeekMatches { get; set; }
        public int WeekWins { get; set; }
        /// <summary>Class matches since the last class change or season reset (capped).</summary>
        public int SinceChange { get; set; } = 1000;
        public int Promotions { get; set; }
        public int Demotions { get; set; }
        public string? LastChange { get; set; }
        public long LastChangeAt { get; set; }
    }

    public static string MetaKey(long cardId) => "class-progress:" + cardId.ToString(CultureInfo.InvariantCulture);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    public static State Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<State>(json, Json) ?? new(); } catch (JsonException) { return new(); }
    }
    public static string Serialize(State s) => JsonSerializer.Serialize(s, Json);

    public static uint Floor(bool team) => team ? 2u : ClassRank.MinClass;

    /// <summary>Monday 00:00 (server zone) of the week holding <paramref name="at"/>, in unix seconds.</summary>
    public static long WeekStartOf(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var day = local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7));
        return new DateTimeOffset(day, zone.GetUtcOffset(day)).ToUnixTimeSeconds();
    }

    /// <summary>2-month season key in the server zone (Jan-Feb = block 0 ...).</summary>
    public static int SeasonOf(DateTimeOffset at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return local.Year * 6 + (local.Month - 1) / 2;
    }

    private static IEnumerable<Threshold> Rows(Context ctx, bool team, uint cls) =>
        ctx.Grades.Where(t => t.TeamType == (team ? ClassRank.TeamTeamType : ClassRank.SoloTeamType) && t.ClassId == cls);

    /// <summary>Width of one grade band in this class (grade 2's band, else 100).</summary>
    public static uint BandWidth(Context ctx, bool team, uint cls)
    {
        var g2 = Rows(ctx, team, cls).FirstOrDefault(t => t.GradeId == 2);
        return g2 is not null && g2.MaxRate >= g2.MinRate ? g2.MaxRate + 1 - g2.MinRate : FallbackBand;
    }

    /// <summary>Rate at or above which a win promotes (null = no grade-1 row for this class).</summary>
    public static double? PromoteAt(Context ctx, bool team, uint cls) =>
        Rows(ctx, team, cls).FirstOrDefault(t => t.GradeId == ClassRank.BestGrade) is { } g1 ? (double)g1.MinRate + BandWidth(ctx, team, cls) : null;

    /// <summary>Rate below which a loss demotes (null = no grade-10 row for this class).</summary>
    public static double? DemoteBelow(Context ctx, bool team, uint cls) =>
        Rows(ctx, team, cls).FirstOrDefault(t => t.GradeId == ClassRank.WorstGrade) is { } g10 ? (double)g10.MaxRate + 1 - BandWidth(ctx, team, cls) : null;

    /// <summary>Rate a card starts the class with after a change.</summary>
    public static float EntryRate(Context ctx, bool team, uint cls, bool up)
    {
        var row = ctx.ChangeRates.FirstOrDefault(r => r.TeamType == (team ? ClassRank.TeamTeamType : ClassRank.SoloTeamType) && r.ClassId == cls);
        var v = row is null ? 0 : up ? row.UpDefaultRate : row.DownDefaultRate;
        return v > 0 ? v : ctx.InitialRate > 0 ? ctx.InitialRate : 1500;
    }

    /// <summary>Rate after an Extreme season reset: the middle of grade 10's usual band.</summary>
    public static float SeasonResetRate(Context ctx, bool team)
    {
        var below = DemoteBelow(ctx, team, ClassRank.MaxClass);
        return below is { } b ? (float)(b + BandWidth(ctx, team, ClassRank.MaxClass) / 2.0) : EntryRate(ctx, team, ClassRank.MaxClass, false);
    }

    /// <summary>
    /// Stores one class result on <paramref name="card"/> with the server owning class changes. Win/lose counters are
    /// counted by the caller. Returns the change made (and the progress state in <see cref="CardRecord.ClassProgress"/>).
    /// </summary>
    public static Change Apply(CardRecord card, bool team, bool win, ClassMatchResult? cm, DateTimeOffset at, Context ctx)
    {
        var p = card.Profile;
        var state = Parse(card.ClassProgress);
        var b = team ? state.Team : state.Solo;
        uint floor = Floor(team);
        uint cls = team ? p.ClassIdTeam : p.ClassIdSolo;
        uint reported = cm is null ? 0 : team ? cm.ClassIdTeam : cm.ClassIdSolo;
        bool reportedOk = reported is >= ClassRank.MinClass and <= ClassRank.MaxClass && reported >= floor;
        if (cls is < ClassRank.MinClass or > ClassRank.MaxClass) cls = reportedOk ? reported : floor;
        if (cls < floor) cls = floor;
        float rate = team ? p.RateTeam : p.RateSolo;
        if (cm is not null && ClassRank.PlausibleRate(cm.AfterRate))
        {
            if (reportedOk && reported != cls && ClassRank.PlausibleRate(cm.BeforeRate) && Math.Abs(cm.BeforeRate - rate) > 0.02f)
            {
                // the cab played from an older class/rate than the card holds now: keep only what this match gained
                var gained = cm.AfterRate - cm.BeforeRate;
                if (Math.Abs(gained) <= 1000f && ClassRank.PlausibleRate(rate + gained)) rate += gained;
            }
            else rate = cm.AfterRate;
        }
        if (cm is not null && cm.GradeId is >= ClassRank.BestGrade and <= ClassRank.WorstGrade)
        {
            if (team) p.GradeTeam = cm.GradeId; else p.GradeSolo = cm.GradeId;
        }

        // week and season windows
        var week = WeekStartOf(at, ctx.Zone);
        if (week != b.WeekStart) { b.WeekStart = week; b.WeekMatches = 0; b.WeekWins = 0; }
        b.WeekMatches++; if (win) b.WeekWins++;
        b.SinceChange = Math.Min(1000, b.SinceChange + 1);
        var change = Change.None;
        var season = SeasonOf(at, ctx.Zone);
        if (cls == ClassRank.MaxClass && b.Season != 0 && season != b.Season)
        {
            rate = SeasonResetRate(ctx, team);
            change = Change.SeasonReset; b.SinceChange = 0; b.WeekMatches = 0; b.WeekWins = 0;
        }
        b.Season = season;

        if (change == Change.None && win && cls < ClassRank.MaxClass)
        {
            bool express = b.WeekMatches >= ExpressMinMatches && b.WeekWins * 100 >= ExpressMinWinPercent * b.WeekMatches;
            bool normal = PromoteAt(ctx, team, cls) is { } up && rate >= up;
            if (normal || express)
            {
                cls++; rate = EntryRate(ctx, team, cls, up: true); b.Promotions++;
                change = normal ? Change.Promoted : Change.ExpressPromoted;
            }
        }
        else if (change == Change.None && !win && cls > floor && b.SinceChange > DemotionGraceMatches
                 && DemoteBelow(ctx, team, cls) is { } down && rate < down)
        {
            cls--; rate = EntryRate(ctx, team, cls, up: false); b.Demotions++;
            change = Change.Demoted;
        }
        if (change is Change.Promoted or Change.ExpressPromoted or Change.Demoted)
        {
            b.SinceChange = 0; b.WeekMatches = 0; b.WeekWins = 0;
            if (team) p.GradeTeam = 0; else p.GradeSolo = 0;   // the old grade belonged to the old class
        }
        if (change != Change.None) { b.LastChange = change.ToString(); b.LastChangeAt = at.ToUnixTimeSeconds(); }

        if (team) { p.ClassIdTeam = cls; p.RateTeam = rate; } else { p.ClassIdSolo = cls; p.RateSolo = rate; }
        card.ClassProgress = Serialize(state);
        card.ClassChangeNote = change == Change.None ? null : $"{(team ? "team" : "solo")} {change} -> class {cls}";
        return change;
    }
}
