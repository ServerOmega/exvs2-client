using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-12-02] The Client's own window on Linux when WebKitGTK isn't available: an already-installed browser in
/// app mode (see <see cref="LinuxAppWindow"/>). Closing it keeps the Client in the tray, or quits it, like the
/// built-in web view window. A second Open raises this window (it is tab kind "shell"); it is not reused by
/// Open in browser.
/// [2026-12-12] Also hosts the Client's own Electron shell (<see cref="LinuxElectronShell"/>, the default window in the
/// AppImage): commands go to it over its standard input ("show PATH", "quit"), it reports the page it is on ("nav PATH"),
/// and it quits by itself once that pipe closes, so it never outlives the Client (quit, update restart or crash).
/// A shell that dies right after starting is reported through <c>startFailed</c> so the caller can use another window.
/// </summary>
internal sealed class LinuxAppHost
{
    private static readonly TimeSpan EarlyExit = TimeSpan.FromSeconds(6);
    private readonly ClientRuntime _rt;
    private readonly LinuxAppWindow.Browser _browser;
    private readonly Action _quit;
    private readonly Action<string>? _startFailed;
    private readonly string _profileDir;
    private Process? _proc;
    private DateTime _startedAt;
    private int _toldTray, _starting;
    private readonly object _stdinLock = new();

    public LinuxAppHost(ClientRuntime rt, LinuxAppWindow.Browser browser, Action quit, Action<string>? startFailed = null)
    {
        _rt = rt; _browser = browser; _quit = quit; _startFailed = startFailed;
        _profileDir = Path.Combine(rt.Config.DataDir, IsElectron ? "electron" : "webview-app");
    }

    bool IsElectron => _browser.Kind == LinuxAppWindow.Kind.Electron;

    public string? CurrentPath { get; private set; }

    /// <summary>Show or raise the window at <paramref name="path"/>. False only when the window couldn't start.</summary>
    public bool Show(string path)
    {
        var dest = string.IsNullOrEmpty(path) ? CurrentPath is { Length: > 0 } last ? last : ClientShell.HomePath : path;
        var url = LinuxAppWindow.ShellUrl(_rt.WebUrl, dest);
        if (url.Length == 0) return false;
        if (IsAlive)
        {
            if (IsElectron) { var go = dest == CurrentPath ? "" : dest; CurrentPath = dest; return Send(LinuxElectronShell.ShowCommand(go)); }
            CurrentPath = dest;
            _ = RaiseAsync(dest);
            return true;
        }
        return Start(url, dest);
    }

    bool IsAlive
    {
        get
        {
            try { return _proc is { HasExited: false }; }
            catch (Exception) { return false; }
        }
    }

    bool Send(string line)
    {
        var p = _proc;
        if (p is null) return false;
        try { lock (_stdinLock) { p.StandardInput.WriteLine(line); p.StandardInput.Flush(); } return true; }
        catch (Exception) { return false; }
    }

    bool Start(string url, string path)
    {
        if (Interlocked.Exchange(ref _starting, 1) == 1 && IsAlive) return true;
        try
        {
            var psi = LinuxAppWindow.StartInfo(_browser, url, _profileDir);
            if (HostProcess.InFlatpak && !IsElectron) psi = HostProcess.Wrap(psi);
            var p = Process.Start(psi);
            if (p is null) { _rt.Log.Warn("client", "Couldn't start " + _browser.Label + " for the Client window."); return false; }
            _proc = p;
            _startedAt = DateTime.UtcNow;
            CurrentPath = path;
            _rt.Log.Info("client", "Built-in web UI window open (" + _browser.WindowWhat + ").");
            if (IsElectron) Watch(p);
            try
            {
                p.EnableRaisingEvents = true;
                p.Exited += (_, _) => OnExited(p, path);
            }
            catch (Exception) { }
            return true;
        }
        catch (Exception ex)
        {
            _rt.Log.Warn("client", "Couldn't start " + _browser.Label + " for the Client window (" + ex.GetType().Name + ").");
            return false;
        }
        finally { Interlocked.Exchange(ref _starting, 0); }
    }

    /// <summary>Read the shell's "nav PATH" lines (the page it is on) and keep its few error lines for the log.</summary>
    void Watch(Process p)
    {
        var errs = 0;
        p.OutputDataReceived += (_, e) => { if (LinuxElectronShell.ParseNav(e.Data) is { } nav && ReferenceEquals(_proc, p)) CurrentPath = nav; };
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data) || Interlocked.Increment(ref errs) > 20) return;
            try { _rt.Log.Info("client-window", e.Data.Length > 300 ? e.Data[..300] : e.Data); } catch (Exception) { }
        };
        try { p.BeginOutputReadLine(); p.BeginErrorReadLine(); } catch (Exception) { }
    }

    void OnExited(Process p, string path)
    {
        if (!ReferenceEquals(_proc, p)) return;
        _proc = null;
        int code = 0;
        try { code = p.ExitCode; } catch (Exception) { }
        // A window that dies at once (missing libraries, a refused sandbox) is not the player closing it: don't quit the Client.
        if (_startFailed is not null && code != 0 && DateTime.UtcNow - _startedAt < EarlyExit)
        {
            _rt.Log.Warn("client", _browser.Label + " stopped right after starting (exit code " + code + ").");
            try { _startFailed(CurrentPath ?? path); } catch (Exception) { }
            return;
        }
        if (!_rt.Settings.CloseToTray) { try { _quit(); } catch (Exception) { } return; }
        if (Interlocked.Exchange(ref _toldTray, 1) == 1) return;
        try { Toast.Show(ClientI18n.Tr(_rt.Settings.Language, "EXVS2 Client is still running"), ClientI18n.Tr(_rt.Settings.Language, "It keeps your card server and LM on. Use the tray icon to open it again or quit.")); } catch (Exception) { }
    }

    async Task RaiseAsync(string path)
    {
        try { await _rt.Tabs.FocusShell(path); } catch (Exception) { }
        TryRaise();
    }

    /// <summary>Best-effort: bring the window forward on X11. On Wayland this usually does nothing, and the page's own window.focus() (from FocusShell) is what works.</summary>
    void TryRaise()
    {
        foreach (var (cmd, args) in new (string, string[])[]
        {
            ("wmctrl", ["-x", "-a", "EXVS2-Client"]),
            ("xdotool", ["search", "--class", "EXVS2-Client", "windowactivate"]),
        })
        {
            if (HostProcess.Which(cmd) is not { } file) continue;
            try
            {
                var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                if (HostProcess.InFlatpak) psi = HostProcess.Wrap(psi);
                using var p = Process.Start(psi);
                if (p is not null && !p.WaitForExit(800)) try { p.Kill(true); } catch (Exception) { }
                if (p is { ExitCode: 0 }) return;
            }
            catch (Exception) { }
        }
    }

    /// <summary>Close the window (quit, restart for an update). The Electron shell is asked first, then its pipe is closed, then it is stopped.</summary>
    public void Close()
    {
        var p = _proc; _proc = null;
        if (p is null) return;
        if (IsElectron)
        {
            try { lock (_stdinLock) { p.StandardInput.WriteLine("quit"); p.StandardInput.Flush(); p.StandardInput.Close(); } } catch (Exception) { }
            try { if (!p.HasExited && !p.WaitForExit(2000)) p.Kill(true); } catch (Exception) { }
            try { p.Dispose(); } catch (Exception) { }
            return;
        }
        try { if (!p.HasExited) p.CloseMainWindow(); } catch (Exception) { }
        try
        {
            if (!p.HasExited && !p.WaitForExit(500)) p.Kill(true);
        }
        catch (Exception) { }
        try { p.Dispose(); } catch (Exception) { }
    }
}
