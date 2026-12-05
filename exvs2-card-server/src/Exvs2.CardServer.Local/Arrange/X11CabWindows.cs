using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>
/// [2026-11-28 Linux tiler] Any X11 window manager (and XWayland windows elsewhere): plain Xlib / EWMH, no xdotool.
/// Monitors come from RandR (<c>XRRGetMonitors</c>) cut to <c>_NET_WORKAREA</c>; windows from <c>_NET_CLIENT_LIST</c>
/// with <c>_NET_WM_PID</c>, their client geometry and <c>_NET_FRAME_EXTENTS</c>; a move is one
/// <c>_NET_MOVERESIZE_WINDOW</c> request to the window manager (so it is never fought), and borderless sets
/// <c>_MOTIF_WM_HINTS</c> decorations off (and back on). Opens its own display connection per call; X errors are
/// swallowed only while that call runs.
/// </summary>
public sealed class X11CabWindows : ICabWindowSystem
{
    private readonly Func<int, IReadOnlyList<int>> _owners;
    private readonly Dictionary<nint, Insets> _unframed = new();   // window → its frame before we hid it
    private readonly object _gate = new();

    public X11CabWindows(string? note, Func<int, IReadOnlyList<int>>? owners = null)
    {
        Note = note;
        _owners = owners ?? (pid => LinuxProcTree.WindowOwners(pid));
    }

    public string? Unsupported => null;
    public string? Note { get; }

    public IReadOnlyList<CabMonitor> Monitors()
    {
        lock (_gate)
            return With(d =>
            {
                var root = XDefaultRootWindow(d);
                var work = Longs(d, root, Atom(d, "_NET_WORKAREA"), 4);
                var desk = Longs(d, root, Atom(d, "_NET_CURRENT_DESKTOP"), 1);
                PxRect? wa = null;
                var di = desk.Length > 0 ? (int)desk[0] : 0;
                if (work.Length >= (di + 1) * 4) wa = new PxRect((int)work[di * 4], (int)work[di * 4 + 1], (int)work[di * 4 + 2], (int)work[di * 4 + 3]);
                else if (work.Length >= 4) wa = new PxRect((int)work[0], (int)work[1], (int)work[2], (int)work[3]);
                var list = new List<CabMonitor>();
                IntPtr p = IntPtr.Zero;
                try { p = XRRGetMonitors(d, root, true, out var n); for (var i = 0; i < n && p != IntPtr.Zero; i++) { var m = Marshal.PtrToStructure<XRRMonitorInfo>(p + i * Marshal.SizeOf<XRRMonitorInfo>()); var b = new PxRect(m.x, m.y, m.width, m.height); list.Add(new CabMonitor(AtomName(d, m.name) ?? $"screen{i}", i + 1, b, Clip(b, wa), 1.0, m.primary != 0)); } }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
                finally { if (p != IntPtr.Zero) XRRFreeMonitors(p); }
                if (list.Count == 0)
                {
                    XGetGeometry(d, root, out _, out _, out _, out var w, out var h, out _, out _);
                    var b = new PxRect(0, 0, (int)w, (int)h);
                    list.Add(new CabMonitor("screen0", 1, b, Clip(b, wa), 1.0, true));
                }
                if (!list.Any(m => m.Primary)) list[0] = list[0] with { Primary = true };
                return (IReadOnlyList<CabMonitor>)list;
            }) ?? Array.Empty<CabMonitor>();
    }

    /// <summary>The work area of a monitor: its bounds cut to the desktop's work area, when that leaves anything.</summary>
    public static PxRect Clip(PxRect b, PxRect? wa)
    {
        if (wa is not { } w || w.W <= 0 || w.H <= 0) return b;
        int x = Math.Max(b.X, w.X), y = Math.Max(b.Y, w.Y), r = Math.Min(b.Right, w.Right), bt = Math.Min(b.Bottom, w.Bottom);
        return r - x >= b.W / 2 && bt - y >= b.H / 2 ? new PxRect(x, y, r - x, bt - y) : b;
    }

    public IReadOnlyList<CabWindow> WindowsOf(int pid)
    {
        var owners = _owners(pid);
        lock (_gate)
            return With(d =>
            {
                var root = XDefaultRootWindow(d);
                var list = new List<CabWindow>();
                var aPid = Atom(d, "_NET_WM_PID"); var aExt = Atom(d, "_NET_FRAME_EXTENTS"); var aState = Atom(d, "_NET_WM_STATE");
                var aType = Atom(d, "_NET_WM_WINDOW_TYPE"); var aNormal = Atom(d, "_NET_WM_WINDOW_TYPE_NORMAL");
                var aHidden = Atom(d, "_NET_WM_STATE_HIDDEN"); var aFull = Atom(d, "_NET_WM_STATE_FULLSCREEN");
                var aMaxV = Atom(d, "_NET_WM_STATE_MAXIMIZED_VERT"); var aMaxH = Atom(d, "_NET_WM_STATE_MAXIMIZED_HORZ"); var aTrans = Atom(d, "WM_TRANSIENT_FOR");
                foreach (var w in Longs(d, root, Atom(d, "_NET_CLIENT_LIST"), 4096))
                {
                    var win = (nuint)(ulong)w;
                    var wp = Longs(d, win, aPid, 1);
                    var owner = wp.Length > 0 ? (int)wp[0] : ResPid(d, win);   // many X programs never set _NET_WM_PID: ask the X server (XRes)
                    if (owner <= 0 || !owners.Contains(owner)) continue;
                    if (XGetGeometry(d, win, out _, out _, out _, out var cw, out var ch, out _, out _) == 0) continue;
                    XTranslateCoordinates(d, win, root, 0, 0, out var cx, out var cy, out _);
                    var ext = Longs(d, win, aExt, 4);
                    var f = ext.Length >= 4 ? new Insets((int)ext[0], (int)ext[2], (int)ext[1], (int)ext[3]) : Insets.Zero;
                    var st = Longs(d, win, aState, 32);
                    var viewable = MapState(d, win) == 2;   // KWin's XWayland can flag a shown window _NET_WM_STATE_HIDDEN; a minimized one isn't viewable
                    var types = Longs(d, win, aType, 8);
                    var full = st.Contains((long)aFull);
                    list.Add(new CabWindow((nint)(long)win, pid, new PxRect(cx - f.Left, cy - f.Top, (int)cw + f.Horizontal, (int)ch + f.Vertical), f,
                        Visible: true, Owned: Longs(d, win, aTrans, 1).Length > 0, Tool: types.Length > 0 && !types.Contains((long)aNormal),
                        Minimized: st.Contains((long)aHidden) && !viewable, Maximized: st.Contains((long)aMaxV) && st.Contains((long)aMaxH), HasCaption: !full && f.Top > 0));
                }
                return (IReadOnlyList<CabWindow>)list;
            }) ?? Array.Empty<CabWindow>();
    }

    public Insets FrameAfter(CabWindow w, bool borderless) { if (borderless) return Insets.Zero; lock (_gate) return _unframed.TryGetValue(w.Handle, out var f) && f.Vertical + f.Horizontal > 0 ? f : w.Frame; }
    public bool FrameRemovedByUs(CabWindow w) { lock (_gate) return _unframed.ContainsKey(w.Handle); }

    /// <summary>The 5 data words of a _NET_MOVERESIZE_WINDOW request: NorthWest gravity, x/y/width/height set, from a pager/tool.</summary>
    public static long[] MoveResizeData(PxRect visible, Insets frameAfter) =>
        new long[] { 1 | (1 << 8) | (1 << 9) | (1 << 10) | (1 << 11) | (2 << 12), visible.X, visible.Y, Math.Max(1, visible.W - frameAfter.Horizontal), Math.Max(1, visible.H - frameAfter.Vertical) };

    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
    {
        lock (_gate)
            return With(d =>
            {
                var root = XDefaultRootWindow(d);
                var win = (nuint)(ulong)(long)w.Handle;
                if (XGetGeometry(d, win, out _, out _, out _, out _, out _, out _, out _) == 0) return PlaceOutcome.Gone;
                var border = borderless ? (w.HasCaption ? 1 : -1) : (_unframed.ContainsKey(w.Handle) ? 0 : -1);
                if (border >= 0)
                {
                    var motif = Atom(d, "_MOTIF_WM_HINTS");
                    var data = new long[] { 2, 0, border == 1 ? 0 : 1, 0, 0 };
                    XChangeProperty(d, win, motif, motif, 32, 0, data, 5);
                }
                var ev = new XClientMessageEvent { type = 33, send_event = 1, display = d, window = win, message_type = Atom(d, "_NET_MOVERESIZE_WINDOW"), format = 32 };
                var md = MoveResizeData(visible, FrameAfter(w, borderless));
                ev.d0 = md[0]; ev.d1 = md[1]; ev.d2 = md[2]; ev.d3 = md[3]; ev.d4 = md[4];
                var ok = XSendEvent(d, root, false, (nint)((1L << 19) | (1L << 20)), ref ev) != 0;   // SubstructureRedirect | SubstructureNotify
                XSync(d, false);
                if (!ok) return PlaceOutcome.Failed;
                if (border == 1) _unframed[w.Handle] = w.Frame; else if (border == 0) _unframed.Remove(w.Handle);
                return PlaceOutcome.Moved;
            }, PlaceOutcome.Failed);
    }

    // ---- Xlib ----
    private static readonly XErrorHandler Quiet = (_, _) => 0;
    private static readonly IntPtr QuietPtr = Marshal.GetFunctionPointerForDelegate(Quiet);

    private static T? With<T>(Func<IntPtr, T> f, T? fallback = default)
    {
        IntPtr d;
        try { d = XOpenDisplay(IntPtr.Zero); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return fallback; }
        if (d == IntPtr.Zero) return fallback;
        var old = XSetErrorHandler(QuietPtr);
        try { return f(d); }
        finally { XSync(d, false); XSetErrorHandler(old); XCloseDisplay(d); }
    }

    private static nuint Atom(IntPtr d, string name) => XInternAtom(d, name, false);

    private static string? AtomName(IntPtr d, nuint atom)
    {
        if (atom == 0) return null;
        var p = XGetAtomName(d, atom);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringAnsi(p); } finally { XFree(p); }
    }

    /// <summary>A format-32 property as longs (Xlib hands those back as C longs).</summary>
    private static long[] Longs(IntPtr d, nuint w, nuint prop, long max)
    {
        if (XGetWindowProperty(d, w, prop, 0, (nint)max, false, 0 /* AnyPropertyType */, out _, out var format, out var n, out _, out var data) != 0 || data == IntPtr.Zero) return Array.Empty<long>();
        try
        {
            if (format != 32 || n == 0) return Array.Empty<long>();
            var a = new long[(int)Math.Min(n, (ulong)max)];
            Marshal.Copy(data, a, 0, a.Length);
            return a;
        }
        finally { XFree(data); }
    }

    /// <summary>XWindowAttributes.map_state (0 unmapped, 1 unviewable, 2 viewable), or -1.</summary>
    private static int MapState(IntPtr d, nuint win)
    {
        var buf = Marshal.AllocHGlobal(256);
        try { return XGetWindowAttributes(d, win, buf) != 0 ? Marshal.ReadInt32(buf, 92) : -1; }
        finally { Marshal.FreeHGlobal(buf); }
    }
    [DllImport(X)] private static extern int XGetWindowAttributes(IntPtr d, nuint w, IntPtr attrs);

    /// <summary>The pid of the X client that owns this window, from the X-Resource extension (0 when unknown).</summary>
    private static int ResPid(IntPtr d, nuint win)
    {
        try
        {
            var spec = new XResClientIdSpec { client = win, mask = 2 /* XRES_CLIENT_ID_PID_MASK */ };
            if (XResQueryClientIds(d, 1, ref spec, out var n, out var ids) != 0 || ids == IntPtr.Zero) return 0;
            try
            {
                var size = Marshal.SizeOf<XResClientIdValue>();
                for (var i = 0; i < (int)n; i++)
                {
                    var p = ids + i * size;
                    if (Marshal.PtrToStructure<XResClientIdValue>(p).mask == 2 && XResGetClientPid(p) is var pid and > 0) return pid;
                }
                return 0;
            }
            finally { XResClientIdsDestroy(n, ids); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct XResClientIdSpec { public nuint client; public uint mask; }
    [StructLayout(LayoutKind.Sequential)] private struct XResClientIdValue { public nuint client; public uint mask; public nint length; public IntPtr value; }
    [DllImport("libXRes.so.1")] private static extern int XResQueryClientIds(IntPtr d, long numSpecs, ref XResClientIdSpec specs, out long numIds, out IntPtr ids);
    [DllImport("libXRes.so.1")] private static extern int XResGetClientPid(IntPtr value);
    [DllImport("libXRes.so.1")] private static extern void XResClientIdsDestroy(long numIds, IntPtr ids);

    private delegate int XErrorHandler(IntPtr display, IntPtr error);
    private const string X = "libX11.so.6";
    [DllImport(X)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X)] private static extern int XCloseDisplay(IntPtr d);
    [DllImport(X)] private static extern nuint XDefaultRootWindow(IntPtr d);
    [DllImport(X)] private static extern nuint XInternAtom(IntPtr d, [MarshalAs(UnmanagedType.LPStr)] string name, bool onlyIfExists);
    [DllImport(X)] private static extern IntPtr XGetAtomName(IntPtr d, nuint atom);
    [DllImport(X)] private static extern int XGetWindowProperty(IntPtr d, nuint w, nuint prop, nint offset, nint length, bool delete, nuint reqType,
        out nuint actualType, out int actualFormat, out ulong nitems, out ulong bytesAfter, out IntPtr data);
    [DllImport(X)] private static extern int XFree(IntPtr p);
    [DllImport(X)] private static extern int XGetGeometry(IntPtr d, nuint drawable, out nuint root, out int x, out int y, out uint w, out uint h, out uint border, out uint depth);
    [DllImport(X)] private static extern bool XTranslateCoordinates(IntPtr d, nuint src, nuint dst, int sx, int sy, out int dx, out int dy, out nuint child);
    [DllImport(X)] private static extern int XSendEvent(IntPtr d, nuint w, bool propagate, nint mask, ref XClientMessageEvent ev);
    [DllImport(X)] private static extern int XSync(IntPtr d, bool discard);
    [DllImport(X)] private static extern int XChangeProperty(IntPtr d, nuint w, nuint prop, nuint type, int format, int mode, long[] data, int n);
    [DllImport(X)] private static extern IntPtr XSetErrorHandler(IntPtr h);
    [DllImport("libXrandr.so.2")] private static extern IntPtr XRRGetMonitors(IntPtr d, nuint w, bool active, out int n);
    [DllImport("libXrandr.so.2")] private static extern void XRRFreeMonitors(IntPtr m);

    [StructLayout(LayoutKind.Sequential)]
    private struct XRRMonitorInfo { public nuint name; public int primary, automatic, noutput, x, y, width, height, mwidth, mheight; public IntPtr outputs; }

    /// <summary>XClientMessageEvent inside a full 192-byte XEvent (64-bit layout).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct XClientMessageEvent
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public nuint serial;
        [FieldOffset(16)] public int send_event;
        [FieldOffset(24)] public IntPtr display;
        [FieldOffset(32)] public nuint window;
        [FieldOffset(40)] public nuint message_type;
        [FieldOffset(48)] public int format;
        [FieldOffset(56)] public long d0;
        [FieldOffset(64)] public long d1;
        [FieldOffset(72)] public long d2;
        [FieldOffset(80)] public long d3;
        [FieldOffset(88)] public long d4;
    }
}
