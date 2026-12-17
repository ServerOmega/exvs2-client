using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-12-01 web-UI-only Client] No window of its own any more: the web UI is the Client. At start it opens the web UI's
/// Home page (status lights, Play, LM, cabs, log) in the built-in window on the system web view, or in the default browser
/// when that is picked in Settings or the web view can't start. The tray icon stays: Open, Open in browser, Quit.
/// Closing the built-in window keeps the Client in the tray, or quits it (Settings › This PC).
/// </summary>
public sealed class App : Application
{
    private TrayIcon? _tray;
    private WebUiHost? _web;
    private PickerHost? _pickers;
    private readonly List<System.Runtime.InteropServices.PosixSignalRegistration> _signals = new();

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Default;
        Name = "EXVS2 Client";
    }

    public static WindowIcon Icon() { using var s = typeof(App).Assembly.GetManifestResourceStream("tray.png")!; return new WindowIcon(new Bitmap(s)); }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desk)
        {
            if (Program.Runtime is null || !Program.Runtime.Started)
            {
                // Couldn't start at all (second copy, bad settings, the port is taken): one small message window.
                // [2026-11-19] Centered, with an OK button.
                var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true, MinWidth = 80, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
                var w = new Window { Title = "EXVS2 Client", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false, Icon = Icon(),
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new StackPanel { Margin = new Thickness(20), Spacing = 16, Children = {
                        new TextBlock { Text = Program.StartError ?? ClientI18n.Tr(Program.Language, "The card server didn't start. See the log in the data folder."), TextWrapping = Avalonia.Media.TextWrapping.Wrap }, ok } } };
                ok.Click += (_, _) => w.Close();
                desk.MainWindow = w;
                w.Closed += (_, _) => desk.Shutdown(2);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var rt = Program.Runtime;
            GuardLayoutFaults(rt);
            // The built-in web UI window is the Client's window now. On Linux, if WebKitGTK isn't installed, a window
            // of an already-installed browser (Chromium --app, or Firefox) is used instead of a normal browser tab.
            var (webOk, webWhat) = WebUiHost.ProbeWindow();
            if (Exvs2.CardServer.Web.LinuxBundledWebKit.Summary is { Length: > 0 } bundled) rt.Log.Info("client", bundled);
            if (webOk)
            {
                _web = new WebUiHost(rt, Quit);
                rt.WebWindow = _web.Show;
                rt.Log.Info("client", "Built-in web UI window available (" + webWhat + "). Settings › This PC picks the window or the browser.");
            }
            else rt.Log.Info("client", "The Client has no window it can use on this PC, so the web UI opens in your browser: " + webWhat);
            // Pickers before the first page load: a first /api/status without them made every Browse… use the in-page dialog.
            _pickers = new PickerHost(rt, () => _web?.Window);
            _tray = new TrayIcon { Icon = Icon(), ToolTipText = "EXVS2 Client", IsVisible = true };
            var menu = new NativeMenu();
            void Item(string t, Action a) { var i = new NativeMenuItem(t); i.Click += (_, _) => a(); menu.Add(i); }
            Item(ClientI18n.Tr(rt.Settings.Language, "Open EXVS2 Client"), Open);
            Item(ClientI18n.Tr(rt.Settings.Language, "Open in browser"), () => rt.OpenWebInBrowser(_web?.CurrentPath ?? ""));
            menu.Add(new NativeMenuItemSeparator());
            Item(ClientI18n.Tr(rt.Settings.Language, "Quit EXVS2 Client"), Quit);
            _tray.Menu = menu;
            _tray.Clicked += (_, _) => Open();
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
            if (Program.Instance is { } inst) inst.ShowRequested += () => Dispatcher.UIThread.Post(Open);   // a second launch
            // [2026-12-12] Linux: a session logout or "kill" (SIGTERM / SIGHUP) quits like the tray's Quit, so the card server
            // stops cleanly and the Client window (Electron) closes with it instead of being left behind.
            if (OperatingSystem.IsLinux())
            {
                foreach (var sig in new[] { System.Runtime.InteropServices.PosixSignal.SIGTERM, System.Runtime.InteropServices.PosixSignal.SIGHUP })
                    _signals.Add(System.Runtime.InteropServices.PosixSignalRegistration.Create(sig, c => { c.Cancel = true; Dispatcher.UIThread.Post(Quit); }));
            }
            rt.Notify += (title, body) => Dispatcher.UIThread.Post(() => Toast.Show(ClientI18n.Tr(rt.Settings.Language, title), ClientI18n.Tr(rt.Settings.Language, body)));
            if (!Program.NoBrowser) rt.OpenStartupBrowser(reopen: Program.ShowUi);
            else rt.Log.Info("client", "Started with --no-browser: the web UI opens from the tray icon (Open EXVS2 Client).");
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Tray Open, tray click and a second launch: the built-in window (or the browser tab) on the page it was on, else Home.</summary>
    private void Open() => Program.Runtime?.OpenWeb(_web?.CurrentPath is { Length: > 0 } p ? p : ClientShell.HomePath);

    private int _layoutFaults;
    /// <summary>
    /// [2026-11-24] A layout exception (Avalonia "Invalid Arrange rectangle") must not end the Client and with it the card
    /// server the cabs use: log it once per kind and carry on. Anything else still ends the process.
    /// </summary>
    private void GuardLayoutFaults(ClientRuntime rt)
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (!IsLayoutFault(e.Exception)) return;
            e.Handled = true;
            if (Interlocked.Increment(ref _layoutFaults) <= 3) try { rt.Log.Warn("client", "window layout error ignored: " + e.Exception.Message); } catch { }
        };
    }
    /// <summary>An InvalidOperationException thrown from Avalonia's layout pass (arrange / measure), nothing else.</summary>
    internal static bool IsLayoutFault(Exception ex) =>
        ex is InvalidOperationException && (ex.StackTrace ?? "").Contains("Avalonia.Layout.", StringComparison.Ordinal);

    private int _quitting;
    /// <summary>
    /// [2026-11-28] Quit / restart. Hiding the tray icon closes its D-Bus connection (Plasma StatusNotifier); that connection's
    /// reader then reports the disconnect to the UI thread with a synchronous Send. Shutting the dispatcher down in the same
    /// breath cancelled that Send and the Client died with "TaskCanceledException ← Tmds.DBus ... Observer.Emit" (a core dump on
    /// every quit, 3 of them today). So: hide the tray, let the dispatcher run the D-Bus disconnect, then shut down.
    /// </summary>
    public void Quit()
    {
        if (Interlocked.Exchange(ref _quitting, 1) != 0) return;
        _web?.Close();
        var lifetime = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        void Stop() { try { lifetime?.Shutdown(); } catch (Exception ex) { Console.Error.WriteLine("shutdown: " + ex.Message); } }
        try { if (_tray is not null) { _tray.IsVisible = false; TrayIcon.SetIcons(this, new TrayIcons()); } }
        catch (Exception ex) { Console.Error.WriteLine("tray: " + ex.Message); }
        if (OperatingSystem.IsLinux()) DispatcherTimer.RunOnce(Stop, TimeSpan.FromMilliseconds(600)); else Stop();
    }
}
