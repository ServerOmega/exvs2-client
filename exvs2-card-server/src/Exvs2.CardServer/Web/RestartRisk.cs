namespace Exvs2.CardServer.Web;

/// <summary>
/// Shown in the confirm step of "Restart card server". Never blocks the restart (the operator decides); it only says what
/// may be disturbed. A card inserted recently with no result saved since means a game or match is probably in progress.
/// </summary>
public sealed record RestartRisk(IReadOnlyList<string> Warnings, bool CabRunning, bool MatchLikely, int OpenCabs = 0)
{
    public static readonly TimeSpan PlayWindow = TimeSpan.FromMinutes(15);

    /// <summary>What happens to open cabs for the few seconds the card server is down.</summary>
    public const string CabSessionNote = "They lose the card server for a few seconds and reconnect on their next request; a cab mid-match may drop that match's results.";

    public static string OpenCabsWarning(int n) =>
        (n == 1 ? "1 cab is open. " : $"{n} cabs are open. ") + CabSessionNote;

    public static RestartRisk From(string? runningCab, bool gameProcess, int lmCabs, DateTimeOffset? lastCardIn, DateTimeOffset? lastResult, DateTimeOffset now, int openCabs = 0)
    {
        var local = openCabs > 0 ? openCabs : runningCab is not null ? 1 : 0;
        var n = Math.Max(local, lmCabs);
        var w = new List<string>();
        if (n > 0) w.Add(OpenCabsWarning(n));
        else if (gameProcess) w.Add("A game program is running on this PC. " + CabSessionNote);
        var match = lastCardIn is { } c && now - c < PlayWindow && (lastResult is null || lastResult < c);
        if (match) w.Add($"A cab may be mid-match (a card was inserted {Ago(now - lastCardIn!.Value)} and no result has been saved since). That match's results may not save.");
        return new RestartRisk(w, runningCab is not null || gameProcess || lmCabs > 0, match, n);
    }

    /// <summary>What to tell the operator before a disruptive action; null when nothing would be disturbed.</summary>
    public string? ConfirmText(string action) => CabRunning || MatchLikely
        ? action + " " + string.Join(" ", Warnings)
        : null;

    private static string Ago(TimeSpan t) => t.TotalMinutes < 1 ? "less than a minute ago" : $"{(int)t.TotalMinutes} min ago";
}
