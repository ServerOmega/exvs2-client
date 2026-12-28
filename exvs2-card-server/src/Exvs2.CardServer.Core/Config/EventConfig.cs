namespace Exvs2.CardServer.Core.Config;

/// <summary>
/// The cab's EVENT mode (Xross Fes) on the VERSUS MODE select screen. The cab shows it only when LoadGameData carries
/// an open event window (<c>fes_setting</c>). Default: open every day, with the rule changing by weekday like the
/// previous card server. docs/EVENT-MODE.md.
/// </summary>
public sealed class EventConfig
{
    /// <summary>Stamped after the one-time default-event migration. Keep the property default at 0 so existing files
    /// without this field are considered once. Version 1 was the daily 1-on-1 default; version 2 restores the weekday
    /// rotation.</summary>
    public const int CurrentDefaultsVersion = 2;

    /// <summary>Off: no event window is sent, and EVENT mode is hidden on the cab.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary><c>weekly</c>: the rule for the local weekday below. <c>fixed</c>: <see cref="FixedRule"/> every day.</summary>
    public string Mode { get; set; } = "weekly";
    public string FixedRule { get; set; } = "attackScoreBattle";
    public string Monday { get; set; } = "dualSelect";
    public string Tuesday { get; set; } = "scoreBattle";
    public string Wednesday { get; set; } = "attackScoreBattle";
    public string Thursday { get; set; } = "attackBoost";
    public string Friday { get; set; } = "oneOnOneAllCost";
    public string Saturday { get; set; } = "exMugenShooting";
    public string Sunday { get; set; } = "unlimitedExBurst";
    /// <summary>Battle timer in seconds sent with the event.</summary>
    public uint TimerSeconds { get; set; } = 210;
    public bool BurstXross { get; set; } = true;
    public uint MatchingBorder { get; set; } = 0;
    /// <summary>0: this install has not been considered for the default-event migration yet.</summary>
    public int EventDefaultsVersion { get; set; }

    public string RuleFor(DayOfWeek d) => Mode.Equals("fixed", StringComparison.OrdinalIgnoreCase) ? FixedRule : d switch
    {
        DayOfWeek.Monday => Monday, DayOfWeek.Tuesday => Tuesday, DayOfWeek.Wednesday => Wednesday,
        DayOfWeek.Thursday => Thursday, DayOfWeek.Friday => Friday, DayOfWeek.Saturday => Saturday, _ => Sunday,
    };

    /// <summary>
    /// One-time: if this config still has the daily 1-on-1 default (fixed 1 on 1 all costs, the default weekday
    /// schedule, timer and flags), switch it back to the weekday rotation. Always stamps
    /// <see cref="EventDefaultsVersion"/> so this never runs again, including for customized configs and for a
    /// player who later chooses daily 1-on-1. Returns whether anything changed.
    /// </summary>
    public static bool ApplyDefaultMigration(EventConfig c)
    {
        if (c.EventDefaultsVersion >= CurrentDefaultsVersion) return false;
        if (MatchesDailyOneOnOneDefault(c))
        {
            c.Mode = "weekly";
            c.FixedRule = "attackScoreBattle";
        }
        c.EventDefaultsVersion = CurrentDefaultsVersion;
        return true;
    }

    /// <summary>True when every field still matches the daily 1-on-1 first-run default.</summary>
    public static bool MatchesDailyOneOnOneDefault(EventConfig c) =>
        c.Enabled
        && Same(c.Mode, "fixed")
        && Same(c.FixedRule, "oneOnOneAllCost")
        && MatchesDefaultWeekAndFlags(c);

    /// <summary>True when every field still matches the weekday-rotation first-run default.</summary>
    public static bool MatchesWeeklyDefault(EventConfig c) =>
        c.Enabled
        && Same(c.Mode, "weekly")
        && Same(c.FixedRule, "attackScoreBattle")
        && MatchesDefaultWeekAndFlags(c);

    static bool MatchesDefaultWeekAndFlags(EventConfig c) =>
        Same(c.Monday, "dualSelect")
        && Same(c.Tuesday, "scoreBattle")
        && Same(c.Wednesday, "attackScoreBattle")
        && Same(c.Thursday, "attackBoost")
        && Same(c.Friday, "oneOnOneAllCost")
        && Same(c.Saturday, "exMugenShooting")
        && Same(c.Sunday, "unlimitedExBurst")
        && c.TimerSeconds == 210
        && c.BurstXross
        && c.MatchingBorder == 0;

    static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
