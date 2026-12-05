using System.Runtime.InteropServices;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-11-22] Windows only: brings the browser window of a web UI tab to the front. Browsers ignore window.focus()
/// from a background tab, so the tab puts a one-time marker in its title (<see cref="WindowPick"/>); this looks for a
/// visible top-level window whose title has it for a few seconds (the tab may be reloading), then restores it if
/// minimized and raises it. SetForegroundWindow is refused for another process's window unless we hold the foreground
/// (true right after a button click in the Client), so the call is made while attached to the current foreground
/// thread's input queue, the same trick as <see cref="Win32Front"/>. Only window titles are read; nothing is injected.
/// Works only while the web UI is the active tab of its window (otherwise its title isn't the window's title); then
/// the page's own title flash is all there is.
/// </summary>
internal static class WebWindowRaise
{
    public static TimeSpan LookFor { get; set; } = TimeSpan.FromSeconds(4);

    public static async Task RaiseAsync(string marker)
    {
        if (!OperatingSystem.IsWindows() || !WindowPick.ValidMarker(marker)) return;
        var until = DateTime.UtcNow + LookFor;
        IntPtr? hwnd = null;
        while (DateTime.UtcNow < until)
        {
            hwnd = WindowPick.ByMarker(Windows(), marker);
            if (hwnd is not null) break;
            await Task.Delay(150);
        }
        // fallback: exactly one window showing a web UI page title
        hwnd ??= WindowPick.ByWebTitle(Windows());
        if (hwnd is { } h && h != IntPtr.Zero) Raise(h);
    }

    private static List<(IntPtr Handle, string Title)> Windows()
    {
        var list = new List<(IntPtr, string)>();
        try
        {
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                var n = GetWindowTextLength(h);
                if (n <= 0 || n > 2048) return true;
                var sb = new StringBuilder(n + 1);
                if (GetWindowText(h, sb, sb.Capacity) > 0) list.Add((h, sb.ToString()));
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception) { }
        return list;
    }

    private static void Raise(IntPtr hwnd)
    {
        try
        {
            AllowSetForegroundWindow(ASFW_ANY);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            var fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint me = GetCurrentThreadId(), them = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
            var attached = them != 0 && them != me && AttachThreadInput(me, them, true);
            try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
            finally { if (attached) AttachThreadInput(me, them, false); }
        }
        catch (Exception) { /* best effort */ }
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    private const int SW_RESTORE = 9, ASFW_ANY = -1;
}
