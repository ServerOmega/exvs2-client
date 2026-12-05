using System.Diagnostics;
using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Restarts the program after an update or a "go back". The path is captured at startup.
/// [2026-12-04] The running Client never swaps its own files (Windows refuses to move the folder that holds a running exe).
/// <see cref="HandOff"/> copies the program to <c>data/updates/helper-*</c> and starts that copy with <c>--apply-update</c>; the
/// Client then exits. <see cref="RunHelper"/> waits for it to exit, swaps the files (<see cref="UpdateApply.Apply"/>), starts
/// the Client again with the same arguments, and watches the start: if the new version ends before it confirms, the earlier
/// files are put back and the earlier version is started again.
/// </summary>
public static class UpdateRestart
{
    public const string HelperFlag = "--apply-update";
    public static readonly string? StartPath = Environment.ProcessPath;
    static UpdateRestart() { } // capture before anything moves

    /// <summary>How long the helper waits for the new version to confirm its start.</summary>
    public static TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>How long the helper waits for the Client to close before it gives up (nothing is changed then).</summary>
    public static TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Where messages go: stderr in the Client; the helper sends them to its log file.</summary>
    public static Action<string> Say { get; set; } = s => { try { Console.Error.WriteLine(s); } catch (Exception) { } };

    /// <summary>
    /// The arguments the Client is started with again after an install or "go back": exactly a normal start. When the UI was open
    /// it is opened again (<c>--show-ui</c>, even if the first start used <c>--no-browser</c>); when it wasn't (an automatic update
    /// nobody watched) nothing pops up.
    /// </summary>
    public static string[] RestartArgs(IEnumerable<string> args, bool uiWasOpen)
    {
        var list = args.Where(a => a != "--show-ui").ToList();
        if (uiWasOpen) { list.RemoveAll(a => a == "--no-browser"); list.Add("--show-ui"); }
        else if (!list.Contains("--no-browser")) list.Add("--no-browser");
        return list.ToArray();
    }

    public static bool IsHelper(string[] args) => args.Length > 0 && args[0] == HelperFlag;

    /// <summary>Waits (up to 30 s) for the process named by --wait-pid, and returns the args without it. A watched relaunch
    /// (<see cref="UpdateRecovery.WatcherEnv"/> = that pid) doesn't wait: the watcher has already let go of the data folder and ports.</summary>
    public static string[] WaitForOld(string[] args)
    {
        var watcher = Environment.GetEnvironmentVariable(UpdateRecovery.WatcherEnv);
        Environment.SetEnvironmentVariable(UpdateRecovery.WatcherEnv, null);
        var i = Array.IndexOf(args, "--wait-pid");
        if (i < 0) return args;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var pid) && watcher != args[i + 1])
        {
            try { using var p = Process.GetProcessById(pid); p.WaitForExit(30_000); } catch (ArgumentException) { } catch (InvalidOperationException) { }
        }
        return args.Take(i).Concat(args.Skip(i + 2)).ToArray();
    }

    // ---- in the Client ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// An install or "go back" is planned: start the update helper and return true (the caller exits right after). When the helper
    /// can't be started, the plan is dropped, a note says why, and the Client is simply started again (nothing was changed).
    /// </summary>
    public static bool HandOff(string dataDir, IEnumerable<string> args) => HandOff(dataDir, args, StartPath, Environment.ProcessId);

    internal static bool HandOff(string dataDir, IEnumerable<string> args, string? exe, int pid)
    {
        if (exe is null) return false;
        var list = args.ToList();
        try
        {
            var helper = PrepareHelper(dataDir, exe);
            var psi = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.CurrentDirectory };
            psi.ArgumentList.Add(HelperFlag);
            psi.ArgumentList.Add("--data"); psi.ArgumentList.Add(Path.GetFullPath(dataDir));
            psi.ArgumentList.Add("--app"); psi.ArgumentList.Add(Path.GetFullPath(exe));
            psi.ArgumentList.Add("--wait-pid"); psi.ArgumentList.Add(pid.ToString());
            psi.ArgumentList.Add("--cwd"); psi.ArgumentList.Add(Environment.CurrentDirectory);
            psi.ArgumentList.Add("--");
            foreach (var a in list) psi.ArgumentList.Add(a);
            psi.Environment.Remove(UpdateRecovery.WatcherEnv);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("the update helper didn't start");
            UpdateApply.Log(dataDir, $"the Client (process {pid}) started the update helper (process {p.Id}) and is closing");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            UpdateApply.ClearPlan(dataDir);
            var why = "The update couldn't be started (" + ex.Message + "). Nothing was changed; check for updates to try again.";
            UpdateApply.Log(dataDir, why);
            UpdateApply.Note(dataDir, why);
            return Relaunch(exe, list, null);
        }
    }

    /// <summary>A fresh copy of the running program outside the program folder, so the helper doesn't hold any file it replaces.</summary>
    internal static string PrepareHelper(string dataDir, string exe)
    {
        var work = Path.Combine(dataDir, "updates");
        Directory.CreateDirectory(work);
        foreach (var old in Directory.GetDirectories(work, UpdateApply.HelperPrefix + "*"))
            try { Directory.Delete(old, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var dir = Path.Combine(work, UpdateApply.HelperPrefix + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, Path.GetFileName(exe));
        File.Copy(exe, copy, true);
        // a framework-dependent program needs its runtimeconfig beside it
        var rc = Path.ChangeExtension(exe, null) + ".runtimeconfig.json";
        if (File.Exists(rc)) File.Copy(rc, Path.Combine(dir, Path.GetFileName(rc)), true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(copy, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute);
        return copy;
    }

    // ---- the helper ----------------------------------------------------------------------------------------------------

    /// <summary><c>--apply-update --data DIR --app EXE --wait-pid PID [--cwd DIR] -- ARGS…</c>. Never shows a window.</summary>
    public static int RunHelper(string[] args)
    {
        string? data = null, app = null, cwd = null; int pid = 0; var rest = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length: data = args[++i]; break;
                case "--app" when i + 1 < args.Length: app = args[++i]; break;
                case "--cwd" when i + 1 < args.Length: cwd = args[++i]; break;
                case "--wait-pid" when i + 1 < args.Length: int.TryParse(args[++i], out pid); break;
                case "--": rest.AddRange(args.Skip(i + 1)); i = args.Length; break;
            }
        }
        if (data is null || app is null) return 64;
        Say = s => UpdateApply.Log(data, s);
        if (cwd is not null && Directory.Exists(cwd)) { try { Environment.CurrentDirectory = cwd; } catch (Exception) { } }
        return RunHelper(data, app, pid, rest);
    }

    internal static int RunHelper(string data, string app, int pid, List<string> rest)
    {
        Say("update helper started; waiting for the Client to close");
        if (pid > 0 && !WaitExit(pid, CloseTimeout))
        {
            UpdateApply.ClearPlan(data);
            const string why = "The Client didn't close in time, so the update wasn't installed. Nothing was changed.";
            Say(why); UpdateApply.Note(data, why);
            return 5;
        }
        var appDir = Path.GetDirectoryName(Path.GetFullPath(app))!;
        var plan = UpdateApply.ReadPlan(data);
        var err = UpdateApply.Apply(appDir, data);
        if (err is not null)
        {
            Say(err); UpdateApply.Note(data, err);
            return Relaunch(app, rest, null) ? 0 : 4;   // the program folder is unchanged: start it as it was
        }
        Say(plan?.Kind == UpdateApply.KindGoBack ? "files put back; starting the Client" : "files replaced; starting the new version");
        var ok = Relaunch(app, rest, data);
        Say("update helper finished");
        return ok ? 0 : 4;
    }

    static bool WaitExit(int pid, TimeSpan timeout)
    {
        try { using var p = Process.GetProcessById(pid); return p.WaitForExit((int)timeout.TotalMilliseconds); }
        catch (ArgumentException) { return true; }          // already gone
        catch (InvalidOperationException) { return true; }
    }

    // ---- start (and watch) ----------------------------------------------------------------------------------------------

    /// <summary>Starts the program at its original path with the same arguments (a plain restart, not an update).</summary>
    public static bool Relaunch(IEnumerable<string> args, string? dataDir = null) => StartPath is not null && Relaunch(StartPath, args, dataDir);

    /// <summary>Starts <paramref name="exe"/> with <paramref name="args"/>. With <paramref name="dataDir"/> and a start check waiting
    /// there, stays to watch the start (see the class notes).</summary>
    public static bool Relaunch(string exe, IEnumerable<string> args, string? dataDir)
    {
        var list = args.ToList();
        var watch = dataDir is not null && UpdateRecovery.ReadStartCheck(dataDir) is not null;
        Process? child;
        try { child = Start(exe, list, watch); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Say("The Client couldn't be started: " + ex.Message + ".");
            if (watch) return PutBack(exe, dataDir!, list);
            Say("Start the program again.");
            return false;
        }
        if (!watch || child is null) { child?.Dispose(); return true; }
        using (child)
        {
            var outcome = UpdateRecovery.WaitForStart(dataDir!, () => { try { return child.HasExited; } catch (InvalidOperationException) { return true; } }, StartTimeout);
            switch (outcome)
            {
                case UpdateRecovery.WatchOutcome.NotStarted:
                    Say("The new version closed before it finished starting.");
                    return PutBack(exe, dataDir!, list);
                case UpdateRecovery.WatchOutcome.StillStarting:
                    Say("The new version is still starting; it was left running.");
                    return true;
                default:
                    Say("The new version started normally.");
                    return true;
            }
        }
    }

    static Process? Start(string exe, List<string> args, bool watch)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--wait-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        if (watch) psi.Environment[UpdateRecovery.WatcherEnv] = Environment.ProcessId.ToString();
        else psi.Environment.Remove(UpdateRecovery.WatcherEnv);
        return Process.Start(psi);
    }

    /// <summary>The new version didn't start: put the earlier files back and start the earlier version (not watched).</summary>
    static bool PutBack(string exe, string dataDir, List<string> args)
    {
        var appDir = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        if (UpdateRecovery.RestoreAfterFailedStart(appDir, dataDir) is { } why)
        {
            Say(why + " Start the program again, or get a fresh copy.");
            return false;
        }
        Say("The earlier version was put back; starting it.");
        try { Start(exe, args, watch: false)?.Dispose(); return true; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        { Say("Couldn't start the earlier version: " + ex.Message + ". Start the program again."); return false; }
    }
}
