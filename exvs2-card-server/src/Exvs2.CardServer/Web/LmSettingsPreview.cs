using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Preview of stand-in / Official / Lite LM settings before a confirmed write. Secrets are
/// shown only as Saved, Not set, Replace or Clear — never as their values. A confirmed save
/// is refused only while a cab is running; if the LM is up and no cab is open, confirm
/// stops the LM, saves, then starts the new mode. Start order is card servers → LM → cabs.
/// </summary>
public static class LmSettingsPreview
{
    public const string StartOrder = "Start in this order: card servers → LM → cabs.";
    public const string CabsRefuse = "A cab is running, so these LM settings can't be saved now. Close the cabs, stop the LM, then save. Start in this order: card servers → LM → cabs.";
    /// <summary>Kept for older messages and tests that still quote the previous wording.</summary>
    public const string RunningRefuse = CabsRefuse;
    public const string StopAndSaveOfficial = "The Official LM is running. Confirm will stop it, save these settings, then start the new mode. Start in this order: card servers → LM → cabs.";
    public const string StopAndSaveLite = "Lite Monitor is running. Confirm will stop it, save these settings, then start the new mode. Start in this order: card servers → LM → cabs.";
    public const string StopAndSaveCustom = "The Custom LM is running. Confirm will stop it, save these settings, then start the new mode. Start in this order: card servers → LM → cabs.";
    public static string StopAndSaveStandin(string kind) =>
        $"The built-in stand-in LM ({kind}) is running inside this Client. It has no separate window, so closing an LM program does not stop it. Confirm will stop it, save these settings, then start the new mode. Start in this order: card servers → LM → cabs.";

    public static string StopAndSaveMessage(LmMode mode) => mode switch
    {
        LmMode.Official => StopAndSaveOfficial,
        LmMode.Lite => StopAndSaveLite,
        LmMode.Custom => StopAndSaveCustom,
        LmMode.Relay => StopAndSaveStandin("Relay"),
        _ => StopAndSaveStandin("Local"),
    };

    public sealed record Row(string File, string Setting, string Before, string After);
    public sealed record Result(
        bool Ok,
        bool HasLmChanges,
        bool LmRunning,
        bool CabsRunning,
        bool CanConfirm,
        bool StopThenSave,
        string? Message,
        string StartOrder,
        IReadOnlyList<Row> Rows,
        IReadOnlyList<string> Notes);

    /// <summary>First problem with the request (same checks as a save), or null.</summary>
    public static string? ValidateEdit(ClientRuntime rt, SettingsEdit edit)
    {
        if (edit.Lm is { } lm && lm.Validate() is { } lmErr) return lmErr;
        if (edit.RelayToken is { Length: > 0 } rtk && rtk.Trim().Any(char.IsControl)) return "The relay token must be one line.";
        if (edit.RelayToken?.Length > 4096 || edit.LmCode?.Length > 4096) return "Secret is too long.";
        if (edit.LmCode is { Length: > 0 } lc && (lc.Trim().Any(char.IsControl) || lc.Trim().Length > 128))
            return "The private LM join code must be one line of at most 128 characters.";
        if (edit.Lm is { Mode: LmMode.Relay } rl)
        {
            if (string.IsNullOrWhiteSpace(rl.HubHost)) return "Relay mode needs the hub's address. Ask your hub operator for it.";
            if (LmSettings.HubHostProblem(rl.HubHost, string.IsNullOrWhiteSpace(edit.RelayToken) ? rt.Lm.ReadRelayTokenForCheck() : edit.RelayToken) is { } hb)
                return hb;
            if (rl.CardSignin)
            {
                if (LmSettings.PassUrlProblem(rl.HubPassUrl) is { } pp) return pp;
            }
            else if (string.IsNullOrWhiteSpace(edit.RelayToken) && !rt.Lm.RelayTokenSet)
                return "Relay mode needs the hub's relay token. Ask your hub operator for this token, or pick the hub from the master list to sign in with your card, or pick Local LM.";
        }
        if (edit.Lm is { HubHost.Length: > 0 } anyLm && (string.IsNullOrWhiteSpace(edit.RelayToken) ? rt.Lm.ReadRelayTokenForCheck() : edit.RelayToken.Trim()) is { Length: > 0 } tok && anyLm.HubHost.Trim() == tok)
            return LmSettings.HubHostProblem(anyLm.HubHost, tok);
        return null;
    }

    public static Result Build(ClientRuntime rt, SettingsEdit edit)
    {
        if (ValidateEdit(rt, edit) is { } err)
            return new Result(false, false, rt.LmIsBusy, rt.CabsAreRunning, false, false, err, StartOrder, Array.Empty<Row>(), new[] { StartOrder });

        var rows = new List<Row>();
        var now = rt.Settings.Lm;
        var next = edit.Lm is { } lm ? lm.Clone() : now.Clone();
        next.LmCode = null;

        void Add(string file, string setting, string before, string after)
        {
            if (!string.Equals(before, after, StringComparison.Ordinal)) rows.Add(new Row(file, setting, before, after));
        }

        string Mode(LmMode m) => m switch
        {
            LmMode.Local => "Local LM (built-in stand-in)",
            LmMode.Relay => "Relay to a hub (built-in stand-in)",
            LmMode.Official => "Official LM",
            LmMode.Lite => "Lite Monitor",
            LmMode.Custom => "Custom exe",
            LmMode.Off => "Off (external / manual)",
            _ => m.ToString(),
        };

        Add("data/client.json", "Mode", Mode(now.Mode), Mode(next.Mode));
        Add("data/client.json", "LM IP", Disp(now.LanIp, "auto"), Disp(next.LanIp, "auto"));
        Add("data/client.json", "Hub host", Blank(now.HubHost), Blank(next.HubHost));
        Add("data/client.json", "Hub port", now.HubPort.ToString(), next.HubPort.ToString());
        Add("data/client.json", "LM name on the hub", Blank(now.Lm), Blank(next.Lm));
        Add("data/client.json", "Hub sign-in", now.CardSignin ? "Card" : "Token", next.CardSignin ? "Card" : "Token");
        Add("data/client.json", "Seats", now.Seats.ToString(), next.Seats.ToString());
        Add("data/client.json", "Discovery port", now.DiscoveryPort.ToString(), next.DiscoveryPort.ToString());
        Add("data/client.json", "Session port", now.SessionPort.ToString(), next.SessionPort.ToString());
        Add("data/client.json", "LM group", now.Group.ToString(), next.Group.ToString());
        Add("data/client.json", "Announce every (ms)", Announce(now.AnnounceIntervalMs), Announce(next.AnnounceIntervalMs));
        Add("data/client.json", "Detect other LMs (ms)", now.DetectMs.ToString(), next.DetectMs.ToString());
        Add("data/client.json", "Ignore other LMs", OnOff(now.IgnoreOtherLms), OnOff(next.IgnoreOtherLms));
        Add("data/client.json", "Relay ID", Blank(now.RelayId, "this PC's name"), Blank(next.RelayId, "this PC's name"));
        Add("data/client.json", "Idle timeout (seconds)", now.IdleSeconds.ToString(), next.IdleSeconds.ToString());
        Add("data/client.json", "Seat hold after drop (seconds)", now.IdleHoldSeconds.ToString(), next.IdleHoldSeconds.ToString());
        Add("data/client.json", "Hub join retry (seconds)", now.JoinRetrySeconds.ToString(), next.JoinRetrySeconds.ToString());
        Add("data/client.json", "Hub quiet timeout (seconds)", now.DeadAfterSeconds.ToString(), next.DeadAfterSeconds.ToString());
        Add("data/client.json", "Seat conflict", Conflict(now.SeatConflict), Conflict(next.SeatConflict));
        Add("data/client.json", "Allowed cab IPv4s", now.AllowCabs is { Count: > 0 } a ? string.Join(", ", a) : "all", next.AllowCabs is { Count: > 0 } b ? string.Join(", ", b) : "all");
        Add("data/client.json", "One LM per cab", OnOff(now.OneLmPerCab), OnOff(next.OneLmPerCab));
        Add("data/client.json", "Per-cab LMs", CabLmText(now), CabLmText(next));
        Add("data/client.json", "Local hub fallback", OnOff(now.LocalFallback), OnOff(next.LocalFallback));
        Add("data/client.json", "Save replays from cabs", OnOff(now.SaveReplays), OnOff(next.SaveReplays));
        Add("data/client.json", "Replay folder", Blank(now.ReplayFolder, "official LM's folder"), Blank(next.ReplayFolder, "official LM's folder"));
        Add("data/client.json", "Hub bind IP", Blank(now.HubBindIp, "any"), Blank(next.HubBindIp, "any"));
        Add("data/client.json", "Official LM exe", Blank(now.OfficialExePath, "auto from a game folder"), Blank(next.OfficialExePath, "auto from a game folder"));
        Add("data/client.json", "Lite Monitor exe", Blank(now.LiteExePath), Blank(next.LiteExePath));
        Add("data/client.json", "Custom LM exe", Blank(now.CustomExePath), Blank(next.CustomExePath));
        Add("data/client.json", "Custom LM arguments", Blank(now.CustomExeArgs), Blank(next.CustomExeArgs));
        Add("data/client.json", "Custom LM working directory", Blank(now.CustomExeWorkDir, "exe folder"), Blank(next.CustomExeWorkDir, "exe folder"));
        Add("data/client.json", "Lite Sub LM mode", OnOff(now.LiteSubLmMode), OnOff(next.LiteSubLmMode));
        Add("data/client.json", "Lite CPU exclusion", OnOff(now.LiteCpuExclusion), OnOff(next.LiteCpuExclusion));
        Add("data/client.json", "Lite defer shutdown", OnOff(now.LiteDeferShutdown), OnOff(next.LiteDeferShutdown));
        Add("data/client.json", "LM-to-cab delay (seconds)", now.LmToCabDelaySeconds.ToString(), next.LmToCabDelaySeconds.ToString());
        Add("data/client.json", "Settings the built-in LM sends to cabs", Boot(now.BootSettings), Boot(next.BootSettings));

        var tokenAfter = !string.IsNullOrWhiteSpace(edit.RelayToken) ? "Replace" : (rt.Lm.RelayTokenSet ? "Saved" : "Not set");
        var tokenBefore = rt.Lm.RelayTokenSet ? "Saved" : "Not set";
        Add("data/relay.token", "Relay token", tokenBefore, tokenAfter);

        string codeBefore = rt.Lm.LmCodeSet ? "Saved" : "Not set";
        string codeAfter = edit.ClearLmCode == true ? "Not set" : !string.IsNullOrWhiteSpace(edit.LmCode) ? "Replace" : codeBefore;
        Add("data/lm.code", "Private LM join code", codeBefore, codeAfter);

        var has = rows.Count > 0;
        var running = rt.LmIsBusy;
        var cabs = rt.CabsAreRunning;
        var notes = new List<string> { StartOrder, "A backup of data/client.json is kept (data/client.json.bak) when that file changes. Token and join-code files are backed up only when they change, and their contents are never shown." };
        if (cabs) notes.Add("A cab is running. Close the cabs before you restart the LM.");
        string? message;
        bool can;
        var stopThen = false;
        if (!has)
        {
            message = "No stand-in or Official/Lite LM settings to change.";
            can = true;
        }
        else if (running && cabs)
        {
            message = CabsRefuse;
            can = false;
        }
        else if (running)
        {
            message = StopAndSaveMessage(now.Mode);
            can = true;
            stopThen = true;
        }
        else
        {
            message = "Confirm to save these LM settings. " + StartOrder;
            can = true;
        }
        return new Result(true, has, running, cabs, can, stopThen, message, StartOrder, rows, notes);
    }

    /// <summary>Error to throw from a confirmed save, or null if the write may go ahead.</summary>
    public static string? RefuseConfirmed(bool confirmLm, bool lmRunning, bool cabsRunning, bool hasLmChanges) =>
        confirmLm && hasLmChanges && lmRunning && cabsRunning ? CabsRefuse : null;

    public static string? RefuseConfirmed(Result preview, bool confirmLm) =>
        RefuseConfirmed(confirmLm, preview.LmRunning, preview.CabsRunning, preview.HasLmChanges);

    static string Disp(string? s, string fallback) => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim();
    static string Blank(string? s, string empty = "(none)") => string.IsNullOrWhiteSpace(s) ? empty : s.Trim();
    static string CabLmText(LmSettings s) => s.CabLms is { Count: > 0 } c ? string.Join("; ", c.Select(b => b.Folder + " → " + b.LmIp + (string.IsNullOrWhiteSpace(b.HubLm) ? "" : " (" + b.HubLm + ")"))) : "none";
    static string OnOff(bool b) => b ? "On" : "Off";
    static string Announce(int ms) => ms == 0 ? "off" : ms.ToString();
    static string Conflict(string s) => s == "replace" ? "Replace with the new cab" : "Keep the cab already in the seat";
    static string Boot(Exvs2LmStandin.Lm.LmBootSettings? s) => s is null || s.IsEmpty ? "As captured (unchanged)" : s.Summary();
}
