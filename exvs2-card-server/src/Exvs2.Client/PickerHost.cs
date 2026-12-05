using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Exvs2.CardServer.Web;

namespace Exvs2.Client;

/// <summary>
/// [2026-12-01 web-UI-only Client] The native folder / file pickers behind every Browse… in the web UI. They used to be
/// owned by the Client's own small window; that window is gone, so a picker is owned by the built-in web UI window when
/// it is open, else by a tiny invisible helper window that exists only while the picker is up. Either way it is brought
/// to the front first (past Windows' focus-steal rule, the request came from the browser or the web view), so the
/// picker appears on top at once.
/// </summary>
internal sealed class PickerHost
{
    private readonly ClientRuntime _rt;
    private readonly Func<Window?> _owner;

    public PickerHost(ClientRuntime rt, Func<Window?> owner)
    {
        _rt = rt; _owner = owner;
        _rt.FolderPicker = ct => PickPathAsync(new PathPick { Folder = true, Title = "Choose a game folder" }, ct);
        _rt.OldServerPicker = (kind, ct) => kind == OldServerPick.Folder
            ? PickPathAsync(new PathPick { Folder = true, Title = "Choose the old card server's folder" }, ct)
            : PickPathAsync(PathPick.ForKind("db"), ct);
        _rt.PathPicker = PickPathAsync;
    }

    private Task<string?> PickPathAsync(PathPick req, CancellationToken ct)
    {
        _ = ct;
        return WithOwnerInFrontAsync(async top =>
        {
            if (req.Folder)
            {
                var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = req.Title, AllowMultiple = false });
                return dirs.Count > 0 ? dirs[0].TryGetLocalPath() : null;
            }
            var types = new List<FilePickerFileType>();
            if (req.Filters is { Count: > 0 })
                foreach (var f in req.Filters)
                    types.Add(new FilePickerFileType(f.Name) { Patterns = f.Patterns });
            types.Add(FilePickerFileTypes.All);
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = req.Title, AllowMultiple = false, FileTypeFilter = types });
            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        });
    }

    private Task<string?> WithOwnerInFrontAsync(Func<TopLevel, Task<string?>> pick)
    {
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var owner = _owner();
            Window? helper = null;
            if (owner is null || !owner.IsVisible)
            {
                // Nothing of ours is on screen (browser mode, or the window was closed to the tray): a 1×1 see-through
                // window to own the picker, closed again right after.
                helper = new Window
                {
                    Title = "EXVS2 Client", Width = 1, Height = 1, SystemDecorations = SystemDecorations.None, ShowInTaskbar = false,
                    Opacity = 0, CanResize = false, Icon = App.Icon(), WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                helper.Show();
                owner = helper;
            }
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            var wasTop = owner.Topmost;
            owner.Topmost = true;
            owner.Activate();
            if (OperatingSystem.IsWindows() && owner.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero) Win32Front.Force(hwnd);
            // Let the window actually map and paint before the dialog asks for its owner (a dialog on an unmapped or
            // minimized owner can open off-screen or come straight back as cancelled).
            await Task.Delay(150);
            owner.Activate();
            try { return await pick(owner); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                _rt.Log.Warn("client", "The picker couldn't open (" + ex.GetType().Name + "): " + ex.Message);
                return null;
            }
            finally
            {
                if (helper is not null) { try { helper.Close(); } catch (Exception) { } }
                else { owner.Topmost = wasTop; owner.Activate(); }
            }
        });
    }
}

/// <summary>
/// Windows only: bring our window to the foreground when another process (the browser) owns it. SetForegroundWindow alone
/// is refused then, so the call is made while our UI thread is attached to the foreground window's input queue, and the
/// window is restored and raised. Read-only towards other processes; nothing is injected.
/// </summary>
internal static class Win32Front
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    private const int SW_RESTORE = 9, SW_SHOW = 5;

    public static void Force(IntPtr hwnd)
    {
        try
        {
            ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
            var fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint me = GetCurrentThreadId(), them = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, IntPtr.Zero);
            var attached = them != 0 && them != me && AttachThreadInput(me, them, true);
            try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
            finally { if (attached) AttachThreadInput(me, them, false); }
        }
        catch (Exception) { /* best effort: Topmost + Activate already ran */ }
    }
}
