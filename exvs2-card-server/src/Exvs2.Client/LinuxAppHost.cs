using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-12-02] The Client's own window on Linux when WebKitGTK isn't available: an already-installed browser in
/// app mode (see <see cref="LinuxAppWindow"/>). Closing it keeps the Client in the tray, or quits it, like the
/// built-in web view window. A second Open raises this window (it is tab kind "shell"); it is not reused by
/// Open in browser.
/// </summary>
internal sealed class LinuxAppHost
{
    private readonly ClientRuntime _rt;
    private readonly LinuxAppWindow.Browser _browser;
    private readonly Action _quit;
    private readonly string _profileDir;
    private Process? _proc;
    private int _toldTray, _starting;

    public LinuxAppHost(ClientRuntime rt, LinuxAppWindow.Browser browser, Action quit)
    {
        _rt = rt; _browser = browser; _quit = quit;
        _profileDir = Path.Combine(rt.Config.DataDir, "webview-app");
    }

    public string? CurrentPath { get; private set; }

    /// <summary>Show or raise the window at <paramref name="path"/>. False only when the browser couldn't start.</summary>
    public bool Show(string path)
    {
        var dest = string.IsNullOrEmpty(path) ? CurrentPath is { Length: > 0 } last ? last : ClientShell.HomePath : path;
        var url = LinuxAppWindow.ShellUrl(_rt.WebUrl, dest);
        if (url.Length == 0) return false;
        if (IsAlive)
        {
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

    bool Start(string url, string path)
    {
        if (Interlocked.Exchange(ref _starting, 1) == 1 && IsAlive) return true;
        try
        {
            var psi = LinuxAppWindow.StartInfo(_browser, url, _profileDir);
            if (HostProcess.InFlatpak) psi = HostProcess.Wrap(psi);
            var p = Process.Start(psi);
            if (p is null) { _rt.Log.Warn("client", "Couldn't start " + _browser.Label + " for the Client window."); return false; }
            _proc = p;
            CurrentPath = path;
            _rt.Log.Info("client", "Built-in web UI window open (" + _browser.WindowWhat + ").");
            try
            {
                p.EnableRaisingEvents = true;
                p.Exited += (_, _) =>
                {
                    if (!ReferenceEquals(_proc, p)) return;
                    _proc = null;
                    if (!_rt.Settings.CloseToTray) { try { _quit(); } catch (Exception) { } return; }
                    if (Interlocked.Exchange(ref _toldTray, 1) == 1) return;
                    try { Toast.Show("EXVS2 Client is still running", "It keeps your card server and LM on. Use the tray icon to open it again or quit."); } catch (Exception) { }
                };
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

    public void Close()
    {
        var p = _proc; _proc = null;
        if (p is null) return;
        try { if (!p.HasExited) p.CloseMainWindow(); } catch (Exception) { }
        try
        {
            if (!p.HasExited && !p.WaitForExit(500)) p.Kill(true);
        }
        catch (Exception) { }
        try { p.Dispose(); } catch (Exception) { }
    }
}
