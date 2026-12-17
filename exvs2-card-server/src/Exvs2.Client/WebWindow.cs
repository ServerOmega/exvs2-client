using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-12-01 EXV-114] The built-in web UI window: the same local pages (http://127.0.0.1:port) in the system web view,
/// WebView2 (the shared Edge runtime) on Windows and WebKitGTK / WPE on Linux, through Avalonia.Controls.WebView (MIT).
/// No browser engine ships with the Client. On Linux the AppImage carries WebKitGTK and uses it when the PC has none
/// (LinuxBundledWebKit); with the AUR package (optional dependency) or the Flatpak, if WebKitGTK isn't there, a window of
/// an already-installed browser is used instead (Firefox-family with its own profile first, then Chromium --app).
/// The default browser stays one click away (the web UI's sidebar and the tray), and takes over for the
/// rest of the session (one plain line, and a toast) if no window can start.
/// [2026-12-01 web-UI-only Client] This is the Client's only window now. It has no bar of its own: Back, Reload and Open in
/// browser are small buttons in the web UI's sidebar, shown only inside this window. Every page of this web UI, Current
/// room included, stays in the window; only other sites open in the browser. Closing it keeps the Client in the tray, or
/// quits it (Settings › This PC › When I close the Client's window).
/// </summary>
public sealed class WebUiHost
{
    private readonly ClientRuntime _rt;
    private readonly Action _quit;
    private readonly LinuxAppWindow.Browser? _appBrowser;
    private WebWindow? _win;
    private LinuxAppHost? _app;
    // [2026-12-12] Linux: the Client's own Electron shell (AppImage), used before the system web view and browsers.
    private readonly LinuxAppWindow.Browser? _electron;
    private LinuxAppHost? _shell;
    private volatile bool _electronFailed;
    private volatile bool _failed;
    private bool _toldTray;

    public WebUiHost(ClientRuntime rt, Action quit, LinuxAppWindow.Browser? appBrowser = null)
    {
        _rt = rt; _quit = quit; _appBrowser = appBrowser ?? (OperatingSystem.IsLinux() ? LinuxAppWindow.Find() : null);
        _electron = OperatingSystem.IsLinux() ? LinuxElectronShell.FindBrowser() : null;
        // A web view that fails inside Avalonia's native control host (child window refused, adapter crash) must not end
        // the Client: treat it as "web view unavailable" and fall back to the browser.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (_win is null || !IsWebViewFault(e.Exception)) return;
            e.Handled = true;
            Fail("The system web view stopped (" + e.Exception.GetType().Name + ").", "");
        };
    }

    /// <summary>The window while it is open (pickers use it as their owner), else null.</summary>
    internal Window? Window => _win;
    /// <summary>The page the window shows (or showed last), for the tray's Open and Open in browser.</summary>
    public string? CurrentPath { get => _shell?.CurrentPath ?? _app?.CurrentPath ?? _current; private set => _current = value; }
    private string? _current;

    internal static bool IsWebViewFault(Exception ex)
    {
        for (var x = (Exception?)ex; x is not null; x = x.InnerException)
        {
            var st = x.StackTrace ?? "";
            if (st.Contains("NativeControlHost", StringComparison.Ordinal) || st.Contains("Avalonia.Controls.WebView", StringComparison.Ordinal)
                || st.Contains("NativeWebView", StringComparison.Ordinal) || st.Contains("WebView2", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Is a system web view installed? Never throws; the reason is for the log.</summary>
    public static (bool Ok, string What) Probe()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var w = WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2);
                return w.IsInstalled ? (true, "WebView2 " + w.Version) : (false, w.UnavailableReason ?? "The WebView2 runtime isn't installed.");
            }
            if (OperatingSystem.IsLinux())
            {
                if (LinuxBundledWebKit.Broken) return (false, LinuxBundledWebKit.Summary);
                // The AppImage's own WebKitGTK (loaded at start, see LinuxBundledWebKit) is used as it is: no WPE.
                if (!LinuxBundledWebKit.Active)
                {
                    var wpe = WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WpeWebKit);
                    if (wpe.IsInstalled) return (true, "WPE WebKit " + wpe.Version);
                }
                var gtk = WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebKitGtk);
                if (gtk.IsInstalled) return (true, "WebKitGTK " + gtk.Version + (LinuxBundledWebKit.Active ? " (comes with this AppImage)" : ""));
                return (false, gtk.UnavailableReason ?? "WebKitGTK (webkit2gtk-4.1) isn't installed.");
            }
            return (false, "No supported system web view on this system.");
        }
        catch (Exception ex) { return (false, "Web view check failed (" + ex.GetType().Name + ")."); }
    }

    /// <summary>[2026-12-02] A Client window is available: the system web view, or on Linux an already-installed browser in app mode.</summary>
    public static (bool Ok, string What) ProbeWindow()
    {
        // [2026-12-12] the Client's own Electron shell (AppImage) needs nothing from the PC
        if (OperatingSystem.IsLinux() && LinuxElectronShell.FindBrowser() is { } shell) return (true, shell.WindowWhat);
        var p = Probe();
        return OperatingSystem.IsLinux() ? LinuxAppWindow.WindowAvailable(p) : p;
    }

    /// <summary>Show or raise the window at <paramref name="path"/>. False once the web view has failed this session.</summary>
    public bool Show(string path)
    {
        if (ShowElectron(path)) return true;
        if (_failed || !HasSystemWebView) return ShowApp(path);
        Dispatcher.UIThread.Post(() => ShowOnUi(path));
        return true;
    }

    bool HasSystemWebView => Probe().Ok && _app is null;

    /// <summary>[2026-12-12] The Electron shell, while it hasn't failed this session. False: use the next window kind.</summary>
    bool ShowElectron(string path)
    {
        if (_electron is null || _electronFailed) return false;
        try
        {
            _shell ??= new LinuxAppHost(_rt, _electron, _quit, ElectronStartFailed);
            if (_shell.Show(path)) return true;
        }
        catch (Exception ex) { _rt.Log.Warn("client", "Couldn't open the Client window (" + ex.GetType().Name + ")."); }
        ElectronFailedOnce();
        return false;
    }

    void ElectronFailedOnce()
    {
        if (_electronFailed) return;
        _electronFailed = true;
        _shell = null;
        _rt.Log.Warn("client", "The Client window (Electron) didn't start; using " + (Probe().Ok ? "the system web view" : _appBrowser?.WindowWhat ?? "your browser") + " instead.");
    }

    /// <summary>The shell died right after starting: use the next window kind for this page and the rest of the session.</summary>
    void ElectronStartFailed(string path)
    {
        ElectronFailedOnce();
        Dispatcher.UIThread.Post(() => { if (!Show(path)) _rt.OpenWebInBrowser(path); });
    }

    bool ShowApp(string path)
    {
        if (_appBrowser is null) return false;
        try
        {
            _app ??= new LinuxAppHost(_rt, _appBrowser, _quit);
            return _app.Show(path);
        }
        catch (Exception ex)
        {
            _rt.Log.Warn("client", "Couldn't open a window of " + _appBrowser.Label + " (" + ex.GetType().Name + ").");
            return false;
        }
    }

    private void ShowOnUi(string path)
    {
        if (_failed) { _rt.OpenWebInBrowser(path); return; }
        try
        {
            if (_win is null)
            {
                var start = string.IsNullOrEmpty(path) ? CurrentPath is { Length: > 0 } last ? last : ClientShell.HomePath : path;
                var w = new WebWindow(_rt, this, start);
                w.Closed += (_, _) => { if (ReferenceEquals(_win, w)) _win = null; };
                _win = w;
                CurrentPath = start;
                w.Show();
            }
            else _win.ShowPath(path);
        }
        catch (Exception ex) { Fail(ClientI18n.Format(_rt.Settings.Language, "The web view couldn't open ({0}).", ex.GetType().Name), path); }
    }

    internal void Navigated(string path) => CurrentPath = path;

    /// <summary>The user closed the window (its X, Alt+F4): free the web view and stay in the tray, or quit.</summary>
    internal void UserClosed()
    {
        if (!_rt.Settings.CloseToTray) { _quit(); return; }
        if (_toldTray) return;
        _toldTray = true;
        try { Toast.Show(ClientI18n.Tr(_rt.Settings.Language, "EXVS2 Client is still running"), ClientI18n.Tr(_rt.Settings.Language, "It keeps your card server and LM on. Use the tray icon to open it again or quit.")); } catch (Exception) { }
    }

    /// <summary>The web view didn't start: log it, say so once, use the browser for the rest of this session.</summary>
    internal void Fail(string why, string path)
    {
        if (_failed) return;
        _failed = true;
        var w = _win; _win = null;
        try { w?.CloseByApp(); } catch (Exception) { }
        var dest = string.IsNullOrEmpty(path) ? _current ?? ClientShell.HomePath : path;
        if (ShowApp(dest))
        {
            _rt.Log.Warn("client", "The system web view didn't start (" + why.Trim().TrimEnd('.') + "). Using " + _appBrowser!.WindowWhat + " instead.");
            return;
        }
        _rt.Log.Warn("client", "Built-in web UI window unavailable: " + why + " Opening the web UI in your browser.");
        try { Toast.Show(ClientI18n.Tr(_rt.Settings.Language, "Opening the web UI in your browser"), ClientI18n.Format(_rt.Settings.Language, "The Client has no window it can use on this PC. {0}", why)); } catch (Exception) { }
        _rt.OpenWebInBrowser(dest);
    }

    public void Close() { try { _shell?.Close(); } catch (Exception) { } try { _win?.CloseByApp(); } catch (Exception) { } _win = null; try { _app?.Close(); } catch (Exception) { } _app = null; }
}

internal sealed class WebWindow : Window
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(20);
    private readonly ClientRuntime _rt;
    private readonly WebUiHost _host;
    private readonly GuardedWebView _view;
    private string _path;
    private bool _ready, _byApp;

    public WebWindow(ClientRuntime rt, WebUiHost host, string path)
    {
        _rt = rt; _host = host; _path = path;
        // [2026-12-13 Home facelift] 1240 x 800 by default (fits a 1366 x 768 laptop), never bigger than the screen's usable
        // area, and the size, position and maximized state are remembered in data/window.json for the next launch.
        Title = "EXVS2 Client"; MinWidth = WindowPlacement.MinWidth; MinHeight = WindowPlacement.MinHeight; Icon = App.Icon();
        PlaceFromSaved();

        _view = new GuardedWebView(rt);
        _view.EnvironmentRequested += OnEnvironment;
        _view.AdapterCreated += (_, _) =>
        {
            _ready = true;
            var i = _view.AdapterInfo;
            _rt.Log.Info("client", $"Built-in web UI window open ({i?.Type} {i?.Version}).");
        };
        _view.NavigationStarted += OnNavigationStarting;
        _view.NavigationCompleted += OnNavigationCompleted;
        _view.NewWindowRequested += OnNewWindow;
        // The first page goes through /client/shell, which marks this web view (a cookie in its own profile) so the pages
        // show their Back / Reload / Open in browser buttons; a normal browser never gets that mark.
        _view.Source = new Uri(_rt.WebUrl + "/client/shell?to=" + Uri.EscapeDataString(string.IsNullOrEmpty(path) ? ClientShell.HomePath : path));
        // [2026-12-01] No bar above the page any more (it was distracting): the web view fills the window.
        Content = _view;

        // WebView2 / WebKit creation is asynchronous; when it never comes up (runtime missing or broken, a profile
        // folder it can't use), fall back to the browser instead of leaving an empty window.
        Opened += (_, _) => DispatcherTimer.RunOnce(() =>
        {
            if (!_ready && IsVisible) _host.Fail("The system web view didn't start within " + (int)StartLimit.TotalSeconds + " s.", _path);
        }, StartLimit);
    }

    private PixelPoint _normalPos;
    private Size _normalSize;

    private void PlaceFromSaved()
    {
        var saved = WindowPlacement.Load(_rt.Config.DataDir);
        var areas = new List<WindowPlacement.Area>(); var primary = 0;
        try
        {
            var all = Screens?.All ?? Array.Empty<Screen>();
            for (var i = 0; i < all.Count; i++)
            {
                var w = all[i].WorkingArea;
                areas.Add(new WindowPlacement.Area(w.X, w.Y, w.Width, w.Height, all[i].Scaling));
                if (all[i].IsPrimary) primary = i;
            }
        }
        catch (Exception ex) { _rt.Log.Warn("client", "Window placement: " + ex.Message); }
        var fit = WindowPlacement.FitTo(saved, areas, primary);
        Width = fit.Width; Height = fit.Height;
        _normalSize = new Size(fit.Width, fit.Height);
        if (fit.Center) WindowStartupLocation = WindowStartupLocation.CenterScreen;
        else { WindowStartupLocation = WindowStartupLocation.Manual; Position = _normalPos = new PixelPoint(fit.X, fit.Y); }
        if (fit.Maximized) WindowState = WindowState.Maximized;
        // the last normal (not maximized or minimized) bounds, so a maximized window comes back to its old size
        PositionChanged += (_, e) => { if (WindowState == WindowState.Normal) _normalPos = e.Point; };
        Resized += (_, e) => { if (WindowState == WindowState.Normal && e.ClientSize.Width > 0 && e.ClientSize.Height > 0) _normalSize = e.ClientSize; };
        Opened += (_, _) => { if (WindowState == WindowState.Normal) _normalPos = Position; };
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (WindowState == WindowState.Normal) { _normalPos = Position; if (ClientSize.Width > 0 && ClientSize.Height > 0) _normalSize = ClientSize; }
        if (_normalSize.Width <= 0 || _normalSize.Height <= 0) return;
        new WindowPlacement { X = _normalPos.X, Y = _normalPos.Y, Width = _normalSize.Width, Height = _normalSize.Height, Maximized = WindowState == WindowState.Maximized }
            .Save(_rt.Config.DataDir);
    }

    /// <summary>Closed by the Client (quit, web view failure), not by the user: no tray notice, no quit.</summary>
    public void CloseByApp() { _byApp = true; Close(); }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_byApp) _host.UserClosed();
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (Local(e.Request) is { } p && !p.StartsWith("/client/shell", StringComparison.Ordinal)) { _path = p; _host.Navigated(p); }
    }

    private Uri Url(string path) => new(_rt.WebUrl + (string.IsNullOrEmpty(path) ? "/" : path));

    /// <summary>Show, raise, and go to <paramref name="path"/> (stay on the current page when it is empty).</summary>
    public void ShowPath(string path)
    {
        if (!string.IsNullOrEmpty(path) && path != _path) { _path = path; _view.Navigate(Url(path)); }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero) Win32Front.Force(hwnd);
    }

    /// <summary>The path of a page on this Client's own web UI, or null for anything else.</summary>
    private string? Local(Uri? u)
    {
        if (u is null || !u.IsAbsoluteUri) return null;
        var home = new Uri(_rt.WebUrl);
        var sameHost = u.Host == home.Host || (u.IsLoopback && home.IsLoopback);   // 127.0.0.1 or localhost
        return u.Scheme == home.Scheme && sameHost && u.Port == home.Port ? u.PathAndQuery + u.Fragment : null;
    }

    private void OnEnvironment(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        // The web view's profile (cookies, cache) lives in the Client's writable data folder, never next to the exe
        // (AppImage, /opt and Program Files are read-only). Dev tools stay off.
        var dir = Path.Combine(_rt.Config.DataDir, "webview");
        try { Directory.CreateDirectory(dir); } catch (Exception ex) { _rt.Log.Warn("client", "Web view profile folder: " + ex.Message); }
        switch (e)
        {
            case WindowsWebView2EnvironmentRequestedEventArgs w:
                w.UserDataFolder = dir;
                break;
            case LinuxWpeWebViewEnvironmentRequestedEventArgs wpe:
                wpe.DataDirectory = Path.Combine(dir, "data");
                wpe.CacheDirectory = Path.Combine(dir, "cache");
                wpe.PreferWebKitGtkInstead = LinuxBundledWebKit.Active;
                break;
            case GtkWebViewEnvironmentRequestedEventArgs gtk:
                gtk.BaseDataDirectory = Path.Combine(dir, "data");
                gtk.BaseCacheDirectory = Path.Combine(dir, "cache");
                break;
        }
    }

    /// <summary>Pages on this Client stay in the window; anything else (help links, GitHub, Discord) opens in the browser.</summary>
    private void OnNavigationStarting(object? sender, WebViewNavigationStartingEventArgs e)
    {
        var u = e.Request;
        if (u is null || !u.IsAbsoluteUri || Local(u) is not null) return;
        if (u.Scheme is "about" or "data" or "blob") return;
        e.Cancel = true;
        OpenOutside(u);
    }

    /// <summary>target=_blank / window.open: pages of this web UI (Current room too) load here; outside links go to the browser.</summary>
    private void OnNewWindow(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Local(e.Request) is { } p) ShowPath(p);
        else if (e.Request is { } u) OpenOutside(u);
    }

    private void OpenOutside(Uri u)
    {
        if (u.Scheme is not ("http" or "https" or "mailto")) { _rt.Log.Info("client", "Built-in web UI window: ignored a " + u.Scheme + ": link."); return; }
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { _rt.Log.Warn("client", "Couldn't open the browser (" + ex.GetType().Name + ")."); }
    }
}

/// <summary>
/// [2026-12-01 EXV-114] NativeWebView whose focus hand-off to WebView2 can't end the Client. Activating the window made
/// Avalonia call ICoreWebView2Controller.MoveFocus, which on the game PC threw "Class not registered" (REGDB_E_CLASSNOTREG)
/// out of the window procedure, an unhandled exception that closed the whole Client (Windows event log 10:35 and 10:37).
/// The focus call is only a nicety (clicking the page still focuses it), so a failure is logged once and ignored.
/// </summary>
internal sealed class GuardedWebView : NativeWebView
{
    private readonly ClientRuntime _rt;
    private int _told;
    public GuardedWebView(ClientRuntime rt) { _rt = rt; }

    protected override void OnGotFocus(Avalonia.Input.GotFocusEventArgs e)
    {
        try { base.OnGotFocus(e); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or ObjectDisposedException or NullReferenceException)
        {
            if (Interlocked.Exchange(ref _told, 1) == 0) _rt.Log.Warn("client", "Built-in web UI window: focus hand-off to the web view failed (" + ex.GetType().Name + ": " + ex.Message + "). Ignored.");
        }
    }
}
