using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-02 update flow] What GET /api/status and /api/op/update say about updates: the Client release, the hook-only release, what is
/// blocking them (named processes), whether "wait until closed" is armed, and the matchmaker's hook-compatibility verdict.
/// Words, versions and process ids only: no paths, hashes, addresses or secrets.
/// </summary>
public static class ClientUpdateView
{
    public static object? Update(ClientRuntime rt, bool op)
    {
        if (rt.Updater is not { } up) return null;
        var st = up.Status;
        var u = rt.Settings.Update;
        var hk = rt.HookUpdate?.Status;
        var clientPending = st.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready or UpdateState.Installing or UpdateState.Failed && st.Available is not null;
        var hookPending = hk is { State: HookUpdateState.Available or HookUpdateState.Downloading or HookUpdateState.Ready or HookUpdateState.Installing };
        // the process list is only read while there is something to apply (the banner polls every few seconds)
        object? blockers = null;
        if (op && (clientPending || hookPending))
        {
            var (procs, other) = rt.UpdateBlockers();
            blockers = new { processes = procs.Select(b => new { kind = b.Kind.ToString().ToLowerInvariant(), pid = b.Pid, text = b.Text }), other };
        }
        return new
        {
            st.State, st.Message, st.Current, st.Available, notes = st.Notes, st.Prerelease, st.Page,
            previous = op ? st.Previous : null, channel = u.Channel, mode = u.Mode,
            notify = u.Notify, checkOnStart = u.CheckOnStart, checkHours = u.CheckHours, checkedAt = st.CheckedAt,
            waiting = op && rt.UpdateWaitArmed, blockers,
            hook = hk is null ? null : new { state = hk.State, hk.Message, hk.Installed, hk.Available, notes = hk.Notes, hk.Prerelease, previous = op ? hk.PreviousVersion : null },
        };
    }

    public static object? HookCompat(ClientRuntime rt, bool op)
    {
        var net = rt.HookNet();
        var v = rt.HookCompatVerdict();
        if (v is null && !net.Conflict)
        {
            // the hook builds agree, but the cabs' netcode settings differ: they would stall against each other
            if (!rt.NetcodeProfile().Conflict) return null;
            return new
            {
                state = "netcode_mismatch",
                message = NetcodeMismatchMessage,
                proto = net.Net.Proto, serverMin = 0, serverMax = 0,
                hook = op ? net.Version : null,
            };
        }
        return new
        {
            state = v?.State ?? "conflict",
            message = v is not null ? (v.Message.Length > 0 ? v.Message : DefaultMessage(v)) : "The hook builds in your game folders can't play each other. Update every cab to the same hook.",
            proto = net.Net.Proto, serverMin = v?.ServerMin ?? 0, serverMax = v?.ServerMax ?? 0,
            hook = op ? net.Version : null,
        };
    }

    public const string NetcodeMismatchMessage =
        "Your game folders use different netcode settings, so your cabs can stall against each other and matchmakers may keep them apart. "
        + "Give every cab the same netcode settings (or lock netcode settings again under Advanced).";

    static string DefaultMessage(Exvs2.CardServer.Local.Parity.HookCompatReply v) => v.UpdateRequired
        ? "This matchmaking server prefers the newest EXVS2 hook. Updating the hook helps you get matched. Nothing is blocked."
        : "This matchmaking server doesn't know your hook version yet. You can still try; or pick another server.";
}
