using System.Diagnostics;
using System.Globalization;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>[2026-11-28 Linux tiler] Which window placer a Linux desktop session gets.</summary>
public enum LinuxBackend { None, KWin, Hyprland, Sway, X11, GnomeWayland }

/// <summary>What <see cref="LinuxDesktop.Detect"/> found: the placer, plus the desktop and session words it saw.</summary>
public sealed record LinuxDesktopInfo(LinuxBackend Backend, string Desktop, string Session, bool Forced);

/// <summary>
/// [2026-11-28 Linux tiler] Picks how cab windows are placed on Linux from the session's environment:
/// <list type="bullet">
/// <item><c>EXVS2_ARRANGE_BACKEND</c> = kwin, hyprland, sway, x11 or none forces one (tests, odd setups).</item>
/// <item><c>HYPRLAND_INSTANCE_SIGNATURE</c> → Hyprland (hyprctl); <c>SWAYSOCK</c> → Sway (swaymsg).</item>
/// <item><c>XDG_CURRENT_DESKTOP</c> containing KDE (Wayland or X11) → a temporary KWin script over D-Bus.</item>
/// <item>GNOME on Wayland → nothing can be moved (Mutter has no public API for it); gamescope sizes still apply.</item>
/// <item>Any other X11 session, or another Wayland desktop with XWayland → plain X11 / EWMH requests.</item>
/// </list>
/// Pure (the environment is passed in) so tests cover every case.
/// </summary>
public static class LinuxDesktop
{
    public const string ForceVar = "EXVS2_ARRANGE_BACKEND";

    public static LinuxDesktopInfo Detect(Func<string, string?> env)
    {
        string V(string k) => (env(k) ?? "").Trim();
        var desktop = V("XDG_CURRENT_DESKTOP");
        if (desktop.Length == 0) desktop = V("XDG_SESSION_DESKTOP");
        if (desktop.Length == 0) desktop = V("DESKTOP_SESSION");
        var session = V("XDG_SESSION_TYPE").ToLowerInvariant();
        var hasWayland = V("WAYLAND_DISPLAY").Length > 0;
        var hasX = V("DISPLAY").Length > 0;
        if (session.Length == 0) session = hasWayland ? "wayland" : hasX ? "x11" : "";
        var forced = V(ForceVar).ToLowerInvariant() switch
        {
            "kwin" or "kde" => LinuxBackend.KWin,
            "hyprland" or "hyprctl" => LinuxBackend.Hyprland,
            "sway" or "swaymsg" => LinuxBackend.Sway,
            "x11" or "xlib" or "ewmh" => LinuxBackend.X11,
            "gnome" => LinuxBackend.GnomeWayland,
            "none" or "off" => LinuxBackend.None,
            _ => (LinuxBackend?)null,
        };
        if (forced is { } f) return new(f, desktop, session, true);
        var words = desktop.ToLowerInvariant().Split(new[] { ':', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (V("HYPRLAND_INSTANCE_SIGNATURE").Length > 0 || words.Contains("hyprland")) return new(LinuxBackend.Hyprland, desktop, session, false);
        if (V("SWAYSOCK").Length > 0 || words.Contains("sway")) return new(LinuxBackend.Sway, desktop, session, false);
        if (words.Contains("kde") || V("KDE_SESSION_VERSION").Length > 0 || V("KDE_FULL_SESSION").Length > 0) return new(LinuxBackend.KWin, desktop, session, false);
        var gnome = words.Any(w => w is "gnome" or "gnome-classic" or "ubuntu" or "unity" or "pop" or "budgie");
        if (session == "wayland" && gnome) return new(LinuxBackend.GnomeWayland, desktop, session, false);
        if (session == "x11" && hasX) return new(LinuxBackend.X11, desktop, session, false);
        if (hasX) return new(LinuxBackend.X11, desktop, session, false);   // another Wayland desktop: only its XWayland windows
        return new(LinuxBackend.None, desktop, session, false);
    }

    public static string Name(LinuxBackend b) => b switch
    {
        LinuxBackend.KWin => "KWin", LinuxBackend.Hyprland => "Hyprland", LinuxBackend.Sway => "Sway", LinuxBackend.X11 => "X11",
        LinuxBackend.GnomeWayland => "GNOME (Wayland)", _ => "none",
    };

    /// <summary>The window placer for this session (or one that explains why nothing can be moved).</summary>
    public static ICabWindowSystem Create(Func<string, string?>? env = null, IArrangeShell? shell = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        shell ??= new ArrangeShell();
        var info = Detect(env);
        return info.Backend switch
        {
            LinuxBackend.KWin => new KWinCabWindows(shell, info),
            LinuxBackend.Hyprland => new HyprlandCabWindows(shell),
            LinuxBackend.Sway => new SwayCabWindows(shell),
            LinuxBackend.X11 => new X11CabWindows(info.Session == "wayland" ? LinuxArrangeText.XWaylandNote : null),
            LinuxBackend.GnomeWayland => new SizeOnlyCabWindows(LinuxArrangeText.Gnome, env("DISPLAY") is { Length: > 0 } ? new X11CabWindows(null) : null),
            _ => new UnsupportedCabWindows(LinuxArrangeText.NoDesktop),
        };
    }
}

/// <summary>[2026-11-28 Linux tiler] English texts (the web UI translates them by their English text; all 5 tables have them).</summary>
public static class LinuxArrangeText
{
    public const string KWinNote = "KDE Plasma: cab windows are placed with a short KWin script over D-Bus.";
    public const string HyprlandNote = "Hyprland: cab windows are made floating and placed with hyprctl.";
    public const string SwayNote = "Sway: cab windows are made floating and placed with swaymsg.";
    public const string XWaylandNote = "This Wayland desktop is reached through XWayland: only cab windows drawn through X11 (Wine without gamescope) can be moved.";
    public const string Gnome = "GNOME on Wayland doesn't let other programs move windows, so the Client can't place the cab windows here. Cabs started through gamescope still open at their tile's size; drag them into place yourself.";
    public const string NoDesktop = "No supported desktop was found (KDE Plasma, Hyprland, Sway or an X11 session), so the Client can't move the cab windows here.";
    public const string Failed = "The desktop didn't move this window.";
}

/// <summary>Runs small helper programs (dbus-send, journalctl, hyprctl, swaymsg). Tests use a fake.</summary>
public interface IArrangeShell
{
    /// <summary>Stdout, or null when the program is missing, failed or took longer than <paramref name="timeoutMs"/>.</summary>
    string? Run(string file, IReadOnlyList<string> args, int timeoutMs = 3000);
}

public sealed class ArrangeShell : IArrangeShell
{
    public string? Run(string file, IReadOnlyList<string> args, int timeoutMs = 3000)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var outTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch (Exception) { } return null; }
            var text = outTask.GetAwaiter().GetResult();
            return p.ExitCode == 0 ? text : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }
}

/// <summary>
/// [2026-11-28 Linux tiler] Which processes' windows count as a cab's window: the cab process itself, and a gamescope
/// above it (gamescope draws the cab in its own window). Stops at this Client's own process, so the Client window is never
/// picked. Reads /proc only.
/// </summary>
public static class LinuxProcTree
{
    public static IReadOnlyList<int> WindowOwners(int cabPid, Func<int, (int Ppid, string Comm)?>? stat = null, int? self = null)
    {
        stat ??= Stat;
        var me = self ?? Environment.ProcessId;
        var list = new List<int> { cabPid };
        var seen = new HashSet<int> { cabPid };
        var pid = cabPid;
        for (var depth = 0; depth < 16; depth++)
        {
            if (stat(pid) is not { } s || s.Ppid <= 1 || s.Ppid == me || !seen.Add(s.Ppid)) break;
            pid = s.Ppid;
            if (stat(pid) is { } up && up.Comm.StartsWith("gamescope", StringComparison.Ordinal)) list.Add(pid);
        }
        return list;
    }

    /// <summary>/proc/&lt;pid&gt;/stat: parent pid and command name, or null.</summary>
    public static (int Ppid, string Comm)? Stat(int pid)
    {
        try
        {
            var s = File.ReadAllText($"/proc/{pid}/stat");
            return Parse(s);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static (int Ppid, string Comm)? Parse(string stat)
    {
        int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
        if (open < 0 || close < open) return null;
        var comm = stat[(open + 1)..close];
        var rest = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return rest.Length >= 2 && int.TryParse(rest[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid) ? (ppid, comm) : null;
    }
}

/// <summary>
/// [2026-11-28 Linux tiler] GNOME on Wayland: the monitors can still be read (through XWayland) so gamescope cabs open at
/// their tile's size, but nothing is moved and the page says why.
/// </summary>
public sealed class SizeOnlyCabWindows : ICabWindowSystem
{
    private readonly ICabWindowSystem? _monitors;
    public SizeOnlyCabWindows(string why, ICabWindowSystem? monitors) { Unsupported = why; _monitors = monitors; }
    public string? Unsupported { get; }
    public string? Note => null;
    public IReadOnlyList<CabMonitor> Monitors() { try { return _monitors?.Monitors() ?? Array.Empty<CabMonitor>(); } catch (Exception) { return Array.Empty<CabMonitor>(); } }
    public IReadOnlyList<CabWindow> WindowsOf(int pid) => Array.Empty<CabWindow>();
    public Insets FrameAfter(CabWindow w, bool borderless) => w.Frame;
    public bool FrameRemovedByUs(CabWindow w) => false;
    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless) => PlaceOutcome.Failed;
}
