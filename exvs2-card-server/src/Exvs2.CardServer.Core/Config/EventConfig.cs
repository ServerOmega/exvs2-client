namespace Exvs2.CardServer.Core.Config;

/// <summary>
/// The cab's EVENT mode (Xross Fes) on the VERSUS MODE select screen. The cab shows it only when LoadGameData carries
/// an open event window (<c>fes_setting</c>). Default: 1 on 1 (all costs), open every day.
/// The previous card server's weekday rotation remains available in weekly mode. docs/EVENT-MODE.md.
/// </summary>
public sealed class EventConfig
{
    /// <summary>Off: no event window is sent, and EVENT mode is hidden on the cab.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary><c>weekly</c>: the rule for the local weekday below. <c>fixed</c>: <see cref="FixedRule"/> every day.</summary>
    public string Mode { get; set; } = "fixed";
    public string FixedRule { get; set; } = "oneOnOneAllCost";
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

    public string RuleFor(DayOfWeek d) => Mode.Equals("fixed", StringComparison.OrdinalIgnoreCase) ? FixedRule : d switch
    {
        DayOfWeek.Monday => Monday, DayOfWeek.Tuesday => Tuesday, DayOfWeek.Wednesday => Wednesday,
        DayOfWeek.Thursday => Thursday, DayOfWeek.Friday => Friday, DayOfWeek.Saturday => Saturday, _ => Sunday,
    };
}
