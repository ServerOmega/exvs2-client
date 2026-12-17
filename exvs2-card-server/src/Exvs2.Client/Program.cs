using System.Runtime.InteropServices;
using Avalonia;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

// exvs2-client [--config FILE] [--headless] [--no-browser]
// The player program: card server + web UI (same port, default 28080) + stand-in LM (Local / Relay / Off) + one log.
// [2026-12-01] No desktop window of its own: the web UI (Home page) in the built-in window or the browser, plus a tray icon.
public static class Program
{
    public static ClientRuntime? Runtime;
    public static string? StartError;
    /// <summary>Saved UI language, when the data folder could be read. Empty follows English until the web UI picks one.</summary>
    public static string Language { get; private set; } = "";
    public static bool NoBrowser;
    /// <summary>[2026-12-04] <c>--show-ui</c>: the Client was restarted for an update while its UI was open; open the UI again.</summary>
    public static bool ShowUi;
    public static SingleInstance? Instance;
    private static volatile bool _restart;

    [STAThread]
    public static int Main(string[] args)
    {
        // [2026-12-04] the update helper: a copy of this program that replaces the files after the Client has closed (no window)
        if (UpdateRestart.IsHelper(args)) return UpdateRestart.RunHelper(args);
        args = UpdateRestart.WaitForOld(args);
        var originalArgs = args;
        string? config = null; bool headless = false, noBrowser = false, allowRoot = Environment.GetEnvironmentVariable("EXVS2_ALLOW_ROOT") == "1";
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" when i + 1 < args.Length: config = args[++i]; break;
                case "--headless": headless = true; break;
                case "--allow-root": allowRoot = true; break;
                case "--no-browser": noBrowser = NoBrowser = true; break;
                case "--show-ui": ShowUi = true; break;
                case "--version": Console.WriteLine("exvs2-client " + Exvs2.CardServer.Hosting.ServerContext.Version); return 0;
                default:
                    AttachParentConsole();
                    Console.Error.WriteLine($"Unknown option {args[i]}. Usage: exvs2-client [--config FILE] [--headless] [--no-browser]. Operator commands (import-legacy, admin, ...) are in exvs2-card-server.");
                    return 64;
            }
        }
        // No display on Linux (SSH, server, service) means headless.
        if (!headless && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            headless = true;
        if (headless) AttachParentConsole();
        // [2026-12-03] AppImage: use the WebKitGTK that comes with it when this PC has none (before any window code).
        if (!headless && OperatingSystem.IsLinux()) Exvs2.CardServer.Web.LinuxBundledWebKit.Prepare();
        // [2026-11-27 plan §8] Linux: the Client opens a web UI and network ports and runs game tools; never as root
        // unless asked for explicitly (containers).
        if (Exvs2.CardServer.Core.Security.LinuxHardening.IsRoot() && !allowRoot)
            return Fail(headless, "Don't run the EXVS2 Client as root. Run it as your normal user (or pass --allow-root if you really mean it, e.g. in a container).");

        LoadedConfig lc;
        try { lc = config is null ? ConfigLoader.LoadOrCreateDefault() : ConfigLoader.LoadOrCreate(config); }
        catch (Exception ex) { return Fail(headless, ClientI18n.Format(Language, "The settings file couldn't be read: {0}", ex.Message)); }

        // One Client per data folder. (The LM has its own per-LAN-IP lock shared with the standalone stand-in/relay,
        // and the port check catches the old card server.)
        // [2026-11-19] Item 25: an OS-held lock (freed when the process ends), a short wait while a copy that was just
        // exited finishes closing, and a second launch brings the running copy's window up instead of only a message.
        Exvs2.CardServer.Core.Security.LinuxHardening.TightenDataDir(lc.DataDir, lc.Path);
        try { Language = ClientSettings.Load(lc.DataDir).Language ?? ""; } catch (Exception) { Language = ""; }
        Instance = SingleInstance.TryAcquire(lc.DataDir, out _);
        if (Instance is null)
        {
            if (!headless && SingleInstance.RequestShow(lc.DataDir)) return 0;
            return Fail(headless, headless ? "The EXVS2 Client is already running with this data folder." : "The EXVS2 Client is already running. Look for its icon in the tray.");
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Instance?.Release();

        // [2026-11-27 plan §7] secrets at rest: probe DPAPI → Secret Service → key file. Never fails startup.
        try { Exvs2.CardServer.Core.Security.Secrets.SecretFiles.Configure(lc.DataDir); }
        catch (Exception ex) { Console.Error.WriteLine("Secret store unavailable, keeping secrets as before: " + ex.GetType().Name); Exvs2.CardServer.Core.Security.Secrets.SecretFiles.Reset(); }
        // [2026-11-27 plan §6] signed matchmaker replies: pins and the optional trust list (mode "pin" by default)
        try { Exvs2.CardServer.Core.Matchmaking.MmTrust.Configure(lc.DataDir); } catch (Exception ex) { Console.Error.WriteLine("Matchmaker trust file unavailable: " + ex.GetType().Name); }
        Runtime = new ClientRuntime(lc, headless);
        Runtime.MigrateSecrets();
        Exvs2.CardServer.Core.Matchmaking.MmTrust.Log = line => Runtime.Log.Info("mm-trust", line);
        // [2026-11-22] Raise the browser window of the web UI tab that was asked to come forward (Windows only).
        if (OperatingSystem.IsWindows() && !headless) Runtime.Tabs.Raise = WebWindowRaise.RaiseAsync;
        if (headless)
        {
            var hc = RunHeadless(Runtime, !noBrowser).GetAwaiter().GetResult();
            return _restart ? Restart(originalArgs) : hc;
        }
        Runtime.RestartRequested += () =>
        {
            _restart = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => (Application.Current as App)?.Quit());
        };
        // The web UI (built-in window or browser) is opened from App once the native pickers are registered (not here:
        // StartAsync runs before Avalonia exists, and a first /api/status then made every Browse… use the in-page dialog).
        try { Runtime.StartAsync(openBrowser: false).GetAwaiter().GetResult(); }
        catch (IOException ex) { StartError = ex.Message; }
        Instance.ListenForShow();
        GuardDbusTeardown();
        var code = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args.Where(a => a != "--headless").ToArray(), Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        _closing = true;
        _exitCode = code;
        Instance.MarkClosing();
        var stop = Runtime.DisposeAsync().AsTask();
        stop.Wait(TimeSpan.FromSeconds(10));
        _shutdownDone.Set();
        if (_restart) return Restart(originalArgs.Contains("--no-browser") ? originalArgs : originalArgs.Append("--no-browser").ToArray());   // a restart isn't a new start: no new browser tab
        Instance.Release();
        return code;
    }

    private static volatile bool _closing;
    private static volatile int _exitCode;
    private static readonly ManualResetEventSlim _shutdownDone = new(false);

    /// <summary>
    /// [2026-11-28] Last guard for the D-Bus (tray / portal) connections Avalonia opens on Linux: when one drops while the
    /// window is being closed, its reader thread's "tell the UI thread" call is cancelled with the dispatcher and, being
    /// thrown on a pool thread, ended the whole process with a core dump (even though the card server was still stopping).
    /// That one, and only that one (a cancel/dispose error whose stack is inside Tmds.DBus), is treated as part of the close:
    /// wait for the normal shutdown to finish, then exit cleanly. Any other unhandled exception still ends the process.
    /// </summary>
    private static void GuardDbusTeardown()
    {
        if (!OperatingSystem.IsLinux()) return;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception ex || !IsDbusTeardownFault(ex)) return;
            try { Console.Error.WriteLine("exvs2-client: a D-Bus connection closed while the window was closing (" + ex.GetType().Name + "); ignored."); } catch { }
            try { Runtime?.Log.Warn("client", "a D-Bus connection (tray/desktop integration) closed while closing: " + ex.GetType().Name + "; ignored"); } catch { }
            if (_closing) _shutdownDone.Wait(TimeSpan.FromSeconds(12));
            Environment.Exit(_closing ? _exitCode : 0);
        };
    }

    /// <summary>True for a cancel / disposed / IO error thrown out of Tmds.DBus's own connection teardown.</summary>
    internal static bool IsDbusTeardownFault(Exception ex)
    {
        if (ex is not (OperationCanceledException or ObjectDisposedException or IOException or AggregateException)) return false;
        var trace = ex.StackTrace ?? "";
        return trace.Contains("Tmds.DBus", StringComparison.Ordinal);
    }

    /// <summary>After an install or "go back" was planned: free the data-folder lock, start the update helper (it replaces the
    /// files once this process has exited and starts the Client again), exit. Any other restart just starts the program again.</summary>
    private static int Restart(string[] args)
    {
        var dataDir = Runtime?.Config.DataDir;
        Instance?.Release(); Instance = null;
        if (dataDir is not null && Exvs2.CardServer.Local.Update.UpdateApply.ReadPlan(dataDir) is not null)
            return UpdateRestart.HandOff(dataDir, UpdateRestart.RestartArgs(args, Runtime?.UiWasOpen == true)) ? 0 : 4;
        return UpdateRestart.Relaunch(args, dataDir) ? 0 : 4;
    }

    private static async Task<int> RunHeadless(ClientRuntime rt, bool openBrowser)
    {
        rt.Log.Line += l => Console.WriteLine($"{l.At:HH:mm:ss} {l.Level,-5} [{l.Source}] {l.Text}");
        try { await rt.StartAsync(openBrowser: false); }
        catch (IOException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        Console.WriteLine($"EXVS2 Client running headless. Web UI: {rt.WebUrl} (Ctrl+C to stop)");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; done.TrySetResult(); });
        using var b = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
        rt.RestartRequested += () => { _restart = true; Console.WriteLine("Updating, the Client will restart…"); done.TrySetResult(); };
        await done.Task;
        Instance?.MarkClosing();
        var stop = rt.DisposeAsync().AsTask();
        var ok = await Task.WhenAny(stop, Task.Delay(10_000)) == stop;
        if (!_restart) Instance?.Release();
        return ok ? 0 : 3;
    }

    private static int Fail(bool headless, string message)
    {
        message = ClientI18n.Tr(Language, message);
        if (headless) { Console.Error.WriteLine(message); return 2; }
        StartError = message; Runtime = null;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>());
        return 2;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
    /// <summary>A WinExe has no console; when started from a terminal, write to that terminal.</summary>
    private static void AttachParentConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (AttachConsole(-1))
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
            }
        }
        catch (Exception) { }
    }
}
