namespace Exvs2.CardServer.Local.Update;

/// <summary>Why this Client counts as out of date (and so plays offline until it is updated).</summary>
public enum OutdatedWhy
{
    None,
    /// <summary>The update check found a Client release newer than this one.</summary>
    NewerRelease,
    /// <summary>A matchmaking server answered <c>updateNeeded: { reason: "client_outdated" }</c> (this Client is below its minimum version).</summary>
    ServerSaid,
}

/// <param name="Active">True = online play is off for cabs that start now, until the Client is updated (a restart on the new version clears it).</param>
/// <param name="Why">What made it active.</param>
/// <param name="Version">The newer release (no "v"), when the update check knows one; null for a server's word alone.</param>
public sealed record OutdatedState(bool Active, OutdatedWhy Why, string? Version)
{
    public static readonly OutdatedState None = new(false, OutdatedWhy.None, null);
}

/// <summary>
/// An out-of-date Client plays offline: when a newer Client release is out (for example pre.14 while this is pre.13), or a matchmaking
/// server says this Client is below its minimum version, cabs that start get no matchmaker and no online traffic from this process,
/// exactly like a cab whose files failed the check. Local play through the stand-in LM still works. Updating (or restarting on the new
/// version) clears it. Words and versions only: no paths, addresses or secrets.
/// <para>"Newer" uses the same rules as the update check (<see cref="AppVersion"/>), so what the banner offers and what turns online play off
/// always agree. Developer and test builds (a "test", "dev", "local" or "proto" part in the version) are never held back by a release
/// check, so local testing keeps working; a matchmaker's own refusal still counts for them.</para>
/// </summary>
public static class OutdatedClient
{
    /// <summary>The reason word a matchmaker sends in <c>updateNeeded</c> for a Client below its minimum version.</summary>
    public const string ServerReason = "client_outdated";

    /// <summary>One plain line for a cab row, a Play message and the logs.</summary>
    public const string Line = "Online play is off because this Client is out of date. Update it to play online; offline play still works.";

    static readonly HashSet<string> DevWords = new(StringComparer.OrdinalIgnoreCase) { "test", "dev", "local", "proto", "snapshot", "nightly", "debug" };

    /// <summary>True for a version like "0.1.0-pre.13-test.abc1234" or "0.0.1-proto" (a developer or test build, not a release).</summary>
    public static bool IsDeveloperBuild(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        var t = version.Trim();
        var plus = t.IndexOf('+');
        var core = plus >= 0 ? t[..plus] : t;   // "+abc1234" is the commit, not a word
        return core.Split('-', '.', '_').Any(DevWords.Contains) || (plus >= 0 && t[(plus + 1)..].Split('-', '.', '_').Any(DevWords.Contains));
    }

    /// <summary>
    /// The verdict from the update check's status. <paramref name="updatesOff"/> (the player turned update checks off) and
    /// <paramref name="developerBuild"/> ignore the release check; <paramref name="serverSaid"/> (a matchmaker refused this version) always counts.
    /// </summary>
    public static OutdatedState Compute(UpdateStatus? st, AppVersion current, bool updatesOff, bool developerBuild, bool serverSaid)
    {
        if (!updatesOff && !developerBuild && st?.Available is { } a && AppVersion.TryParse(a, out var newer) && newer > current)
            return new(true, OutdatedWhy.NewerRelease, newer.ToString());
        return serverSaid ? new(true, OutdatedWhy.ServerSaid, null) : OutdatedState.None;
    }

    /// <summary>The log line when online play turns off.</summary>
    public static string LogLine(OutdatedState s) => s.Version is { } v
        ? $"A newer Client (v{v}) is out, so online play is off until this Client is updated. Offline play still works."
        : "A matchmaking server says this Client is out of date, so online play is off until it is updated. Offline play still works.";
}
