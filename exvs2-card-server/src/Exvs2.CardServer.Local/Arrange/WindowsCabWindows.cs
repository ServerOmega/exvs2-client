using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>
/// [2026-11-27 arrange cabs] Windows: reads monitors and a process's top-level windows, and moves one window with a
/// single <c>SetWindowPos</c> (no z-order change, never activated, asynchronous so a busy game can't stall the Client).
/// Runs per-monitor DPI aware on the calling thread so every rectangle is in physical pixels. The optional borderless
/// mode only clears the caption / sizing-border style bits and remembers the old style, so it can be put back; nothing
/// else about the game window or process is touched.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCabWindows : ICabWindowSystem
{
    private sealed record Saved(int Pid, long Style, Insets Frame, Insets Invisible);
    private readonly Dictionary<nint, Saved> _framesRemoved = new();
    private readonly object _gate = new();

    public string? Unsupported => null;
    public string? Note { get; } = UnderWine() ? "The Client is running under Wine: window moves go through Wine, and your window manager may still change them." : null;

    public IReadOnlyList<CabMonitor> Monitors()
    {
        using var dpi = new DpiScope();
        var list = new List<CabMonitor>();
        MonitorEnumProc cb = (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfoW(h, ref mi)) return true;
            double scale = 1.0;
            try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0 && dx > 0) scale = dx / 96.0; } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
            list.Add(new CabMonitor(mi.szDevice ?? "", list.Count + 1, R(mi.rcMonitor), R(mi.rcWork), scale, (mi.dwFlags & 1) != 0));
            return true;
        };
        EnumDisplayMonitors(0, 0, cb, 0);
        GC.KeepAlive(cb);
        return list;
    }

    public IReadOnlyList<CabWindow> WindowsOf(int pid)
    {
        using var dpi = new DpiScope();
        var list = new List<CabWindow>();
        EnumWindowsProc cb = (h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner == pid) { var w = Read(h, pid); if (w is not null) list.Add(w); }
            return true;
        };
        EnumWindows(cb, 0);
        GC.KeepAlive(cb);
        return list;
    }

    public bool FrameRemovedByUs(CabWindow w) { lock (_gate) return _framesRemoved.TryGetValue(w.Handle, out var s) && s.Pid == w.Pid; }

    public Insets FrameAfter(CabWindow w, bool borderless)
    {
        if (borderless) return Insets.Zero;
        lock (_gate) return _framesRemoved.TryGetValue(w.Handle, out var s) && s.Pid == w.Pid ? s.Frame : w.Frame;
    }

    /// <summary>
    /// [2026-11-30 hung cab] Windows' own "Not responding" flag, then a no-op WM_NULL ping that gives up after
    /// <see cref="PingMs"/> (SMTO_ABORTIFHUNG), so a window that froze only a moment ago is caught too. Never waits longer.
    /// </summary>
    public bool Responding(CabWindow w)
    {
        if (!IsWindow(w.Handle)) return true;   // gone: Place reports that
        if (IsHungAppWindow(w.Handle)) return false;
        return SendMessageTimeoutW(w.Handle, WM_NULL, 0, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG, PingMs, out _) != 0;
    }

    public PxRect? RectNow(CabWindow w)
    {
        using var dpi = new DpiScope();
        if (!IsWindow(w.Handle)) return null;
        GetWindowThreadProcessId(w.Handle, out var owner);
        if (owner != w.Pid || !GetWindowRect(w.Handle, out var wr)) return null;
        return Visible(w.Handle, wr);
    }

    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
    {
        using var dpi = new DpiScope();
        if (!IsWindow(w.Handle)) return PlaceOutcome.Gone;
        GetWindowThreadProcessId(w.Handle, out var owner);
        if (owner != w.Pid) return PlaceOutcome.Gone;   // the window went away and its handle was reused
        // [2026-11-30] SetWindowLongPtr on another program's window waits for it to answer WM_STYLECHANGING: a frozen
        // cab would hold the tiler forever (cab 1 did, and every Arrange now after it was refused as "already arranging")
        if (!Responding(w)) return PlaceOutcome.NotResponding;
        var style = GetStyle(w.Handle);
        Saved? saved; lock (_gate) { _framesRemoved.TryGetValue(w.Handle, out saved); if (saved is not null && saved.Pid != w.Pid) { _framesRemoved.Remove(w.Handle); saved = null; } }
        var flags = SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS;
        var invisible = Invisible(w.Handle);
        if (borderless && saved is null && (style & FrameBits) != 0)
        {
            // drop the caption and sizing border (remember the old style so it can be put back)
            lock (_gate) _framesRemoved[w.Handle] = new Saved(w.Pid, style, w.Frame, invisible);
            SetStyle(w.Handle, style & ~FrameBits);
            flags |= SWP_FRAMECHANGED;
            invisible = Insets.Zero;
        }
        else if (!borderless && saved is not null)
        {
            SetStyle(w.Handle, saved.Style);
            lock (_gate) _framesRemoved.Remove(w.Handle);
            flags |= SWP_FRAMECHANGED;
            invisible = saved.Invisible;
        }
        else if (borderless && saved is not null) invisible = Insets.Zero;
        var x = visible.X - invisible.Left; var y = visible.Y - invisible.Top;
        var cx = visible.W + invisible.Horizontal; var cy = visible.H + invisible.Vertical;
        return SetWindowPos(w.Handle, 0, x, y, cx, cy, flags) ? PlaceOutcome.Moved : PlaceOutcome.Failed;
    }

    private static CabWindow? Read(nint h, int pid)
    {
        if (!GetWindowRect(h, out var wr)) return null;
        var style = GetStyle(h);
        var ex = GetWindowLongPtrW(h, GWL_EXSTYLE).ToInt64();
        var vis = Visible(h, wr);
        var frame = Insets.Zero;
        if (GetClientRect(h, out var cr))
        {
            var p = new POINT();
            if (ClientToScreen(h, ref p))
                frame = new Insets(Math.Max(0, p.X - vis.X), Math.Max(0, p.Y - vis.Y), Math.Max(0, vis.Right - (p.X + cr.Right)), Math.Max(0, vis.Bottom - (p.Y + cr.Bottom)));
        }
        var cloaked = false;
        try { cloaked = DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int c, sizeof(int)) == 0 && c != 0; } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return new CabWindow(h, pid, vis, frame, IsWindowVisible(h), GetWindow(h, GW_OWNER) != 0, (ex & WS_EX_TOOLWINDOW) != 0, cloaked,
            IsIconic(h), IsZoomed(h), (style & WS_CAPTION) == WS_CAPTION, IsHungAppWindow(h));
    }

    /// <summary>The window as drawn (DWM frame bounds), without the invisible resize borders of Windows 10/11.</summary>
    private static PxRect Visible(nint h, RECT wr)
    {
        try { if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT fb, Marshal.SizeOf<RECT>()) == 0 && fb.Right > fb.Left) return R(fb); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return R(wr);
    }

    private static Insets Invisible(nint h)
    {
        if (!GetWindowRect(h, out var wr)) return Insets.Zero;
        var v = Visible(h, wr);
        return new Insets(Math.Max(0, v.X - wr.Left), Math.Max(0, v.Y - wr.Top), Math.Max(0, wr.Right - v.Right), Math.Max(0, wr.Bottom - v.Bottom));
    }

    private static PxRect R(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    private static long GetStyle(nint h) => GetWindowLongPtrW(h, GWL_STYLE).ToInt64();
    private static void SetStyle(nint h, long style) => SetWindowLongPtrW(h, GWL_STYLE, new nint(style));

    private static bool UnderWine()
    {
        try { return NativeLibrary.TryLoad("ntdll.dll", out var nt) && NativeLibrary.TryGetExport(nt, "wine_get_version", out _); }
        catch (Exception) { return false; }
    }

    /// <summary>Per-monitor DPI awareness (v2) for this thread while the tiler reads or moves windows; put back after.</summary>
    private readonly struct DpiScope : IDisposable
    {
        private readonly nint _old;
        public DpiScope()
        {
            _old = 0;
            try { _old = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
        public void Dispose()
        {
            if (_old == 0) return;
            try { SetThreadDpiAwarenessContext(_old); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    /// <summary>How long the WM_NULL ping may wait for a busy (not yet "Not responding") window.</summary>
    public const uint PingMs = 300;
    private const uint WM_NULL = 0, SMTO_BLOCK = 0x0001, SMTO_ABORTIFHUNG = 0x0002;
    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, GW_OWNER = 4, DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;
    private const long WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000, WS_EX_TOOLWINDOW = 0x80;
    private const long FrameBits = WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020, SWP_NOOWNERZORDER = 0x0200, SWP_ASYNCWINDOWPOS = 0x4000;
    private static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? szDevice;
    }
    private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, nint lprc, nint data);
    private delegate bool EnumWindowsProc(nint hwnd, nint data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc cb, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX mi);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hMonitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int value, int size);
}
