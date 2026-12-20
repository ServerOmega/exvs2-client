namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>[2026-12-06 netcode active] One cab's online status: its game exe and whether its netcode turned on at boot.</summary>
public enum CabNetState
{
    /// <summary>The exe is the original (or a test override) and the hook says its netcode is on.</summary>
    Ok,
    /// <summary>Nothing to say: the cab isn't running, or an older hook runs that doesn't report its netcode (it is not held back).</summary>
    Unknown,
    /// <summary>The cab just came up and its hook hasn't reported yet (within <see cref="CabNetStatus.Grace"/>).</summary>
    Checking,
    /// <summary>The game exe isn't the original.</summary>
    ExeFailed,
    /// <summary>The hook reports a concrete failure of its netcode installation.</summary>
    NetcodeOff,
}

/// <summary>A cab's status. <see cref="ExeOk"/> / <see cref="NetActive"/> are what presence reports (null = not known).</summary>
public sealed record CabNetCheck(CabNetState State, string? Message, bool? ExeOk, bool? NetActive)
{
    /// <summary>True when this cab must not queue online (or not yet, while <see cref="CabNetState.Checking"/>).</summary>
    public bool BlocksOnline => State is CabNetState.ExeFailed or CabNetState.NetcodeOff or CabNetState.Checking;
}

/// <summary>
/// [2026-12-06 netcode active] Decides per cab whether it may go online: the game exe allowlist (<see cref="GameExeTrust"/>) plus the
/// hook's own report in <c>xinput-hook-live.json</c> (<see cref="HookLiveStatus"/>). The live file only appears once the game has
/// started, so a cab that just came up is "checking" for a short grace period instead of failing.
/// </summary>
public static class CabNetStatus
{
    /// <summary>How long a new cab without a live file is still checking, rather than unknown.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan OffConfirmation = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ActiveCarry = TimeSpan.FromMinutes(2);
    /// <summary>How long the cab's RegisterPcb waits for its live file before deciding (the hook writes it before the game's own
    /// network code runs, so this is normally instant).</summary>
    public static readonly TimeSpan BootWait = TimeSpan.FromSeconds(4);

    public const string NetcodeOffLine =
        "Online play is off for this cab: its netcode didn't turn on. Close the game and start it again.";
    public const string NoStatusLine =
        "Online play is off for this cab: its netcode couldn't be checked. Close the game and start it again.";
    public const string CheckingLine = "Checking this cab's netcode. Online play opens in a few seconds.";

    /// <summary>
    /// <paramref name="exe"/>: the cab exe's online advice (null = not checked). <paramref name="live"/>: a fresh live file or null.
    /// <paramref name="upFor"/>: how long the cab has been running (null = not running).
    /// </summary>
    public static CabNetCheck Decide(GameExeTrust.Advice? exe, HookLiveSnap? live, TimeSpan? upFor)
    {
        bool? exeOk = exe is null ? null : exe.Kind != GameExeTrust.Kind.Block;
        bool? net = live?.Status is { } st ? st.Active : null;
        if (exe is { Kind: GameExeTrust.Kind.Block })
            return new(CabNetState.ExeFailed, exe.Message ?? GameExeTrust.OnlineModified, false, net);
        if (live is null)
        {
            if (upFor is null) return new(CabNetState.Unknown, null, exeOk, null);
            if (upFor.Value < Grace) return new(CabNetState.Checking, CheckingLine, exeOk, null);
            return new(CabNetState.Unknown, null, exeOk, null);
        }
        // an older hook: its live file is fresh (so its detours and delay poll run) but it doesn't report the rest
        if (live.Status is null) return new(CabNetState.Unknown, null, exeOk, null);
        if (!live.Status.Active && !OffEvidence(live.Status))
            return new(CabNetState.Unknown, null, exeOk, null);
        return live.Status.Active
            ? new(CabNetState.Ok, null, exeOk, true)
            : new(CabNetState.NetcodeOff, NetcodeOffLine, exeOk, false);
    }

    private static bool OffEvidence(HookLiveStatus status) =>
        status.DynamicDelay is 0 or -1 || status.PatchCheck == 0 || status.DetourCheck == 0
        || status.Build == 0 || status.DelayPoll == 0 || status.DetourCheck == 1 && status.Detours == 0;

    /// <summary>One log line for a cab's status: flags and counts only, never an address, path or byte.</summary>
    public static string LogLine(string cab, CabNetCheck c, HookLiveStatus? st) =>
        $"{cab}: online {(c.BlocksOnline ? "off" : "on")} (exe {(c.ExeOk is null ? "not checked" : c.ExeOk == true ? "ok" : "not original")}, netcode " +
        (st is null ? (c.NetActive == true ? "last confirmed on (no fresh status)" : c.State == CabNetState.Unknown ? "not reported" : "no status") :
            $"{(c.NetActive is null ? "unknown" : c.NetActive == true ? st.Active ? "on" : "last confirmed on" : "off")}: DynamicInputDelay {st.DynamicDelay}, patch check {st.PatchCheck}, sites {st.Patched}, " +
            $"already in exe {st.OnDisk}, detour check {st.DetourCheck}, detours {st.Detours}, delay poll {st.DelayPoll}, build {st.Build}") + ")";
}
