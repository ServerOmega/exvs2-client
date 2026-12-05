using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>
/// A top-level window as the tiler sees it. <see cref="Rect"/> is the visible window (no invisible resize borders);
/// <see cref="Frame"/> is the caption and borders around the game picture.
/// </summary>
public sealed record CabWindow(nint Handle, int Pid, PxRect Rect, Insets Frame, bool Visible = true, bool Owned = false, bool Tool = false,
    bool Cloaked = false, bool Minimized = false, bool Maximized = false, bool HasCaption = true, bool Hung = false);

/// <summary>[2026-11-30] <see cref="NotResponding"/>: the window's program isn't answering, so nothing was changed.</summary>
public enum PlaceOutcome { Moved, Failed, Gone, NotResponding }

/// <summary>
/// [2026-11-27 arrange cabs] The only things the tiler may do to a cab: list its top-level windows and move/resize one
/// (plus, only when the operator turned it on, drop or put back the window frame). No injection, no input, no closing,
/// nothing inside the game process. Windows has the real one; Linux has <see cref="UnsupportedCabWindows"/> for now.
/// </summary>
public interface ICabWindowSystem
{
    /// <summary>Null = windows can be arranged here; otherwise why not (shown on the page).</summary>
    string? Unsupported { get; }
    /// <summary>A note shown with the plan (e.g. running under Wine), or null.</summary>
    string? Note { get; }
    IReadOnlyList<CabMonitor> Monitors();
    /// <summary>Top-level windows owned by this process id (read-only).</summary>
    IReadOnlyList<CabWindow> WindowsOf(int pid);
    /// <summary>The frame this window will have after <see cref="Place"/> with this borderless choice.</summary>
    Insets FrameAfter(CabWindow w, bool borderless);
    /// <summary>True when the frame of this window was removed by us (and can be put back).</summary>
    bool FrameRemovedByUs(CabWindow w);
    /// <summary>One move/resize of this window so its visible rectangle is <paramref name="visible"/>. Never activates it.</summary>
    PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless);
    /// <summary>
    /// [2026-11-30 hung cab] False when the window's program isn't answering ("Not responding" on Windows). Changing the
    /// frame style of such a window waits for it to answer, so the tiler leaves it alone. Default: the flag read with the window.
    /// </summary>
    bool Responding(CabWindow w) => !w.Hung;
    /// <summary>[2026-11-30] The window's visible rectangle right now (to check a move landed), or null when it can't be read.</summary>
    PxRect? RectNow(CabWindow w) => null;
}

/// <summary>Linux (cabs under Wine/Proton) and anything else: nothing is moved, and the page says why.</summary>
public sealed class UnsupportedCabWindows : ICabWindowSystem
{
    public const string LinuxMessage = "Arranging cab windows works on Windows only for now. On Linux the cabs run under Wine or Proton and the Client doesn't move their windows; use your desktop's window tiling instead.";
    public UnsupportedCabWindows(string? why = null) { Unsupported = why ?? LinuxMessage; }
    public string? Unsupported { get; }
    public string? Note => null;
    public IReadOnlyList<CabMonitor> Monitors() => Array.Empty<CabMonitor>();
    public IReadOnlyList<CabWindow> WindowsOf(int pid) => Array.Empty<CabWindow>();
    public Insets FrameAfter(CabWindow w, bool borderless) => w.Frame;
    public bool FrameRemovedByUs(CabWindow w) => false;
    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless) => PlaceOutcome.Failed;
}

/// <summary>A cab from the Client's own game folders whose exact exe is running. Slot 1 = the first game folder.</summary>
public sealed record RunningCab(int Slot, string Id, string Name, int Pid);

/// <summary>[2026-11-27 arrange cabs] Which windows belong to which cab. Pure, so tests use fakes.</summary>
public static class CabWindowMatch
{
    /// <summary>Windows smaller than this (splash, IME, helper) are never a cab's game window.</summary>
    public const int MinSide = 64;

    /// <summary>
    /// The cabs (in game-folder order) whose <c>vsac29_Release.exe</c> runs from exactly that folder. A process whose path
    /// couldn't be read is never used: the tiler only touches processes it can tie to one of its own cab folders.
    /// </summary>
    public static IReadOnlyList<RunningCab> RunningCabs(IReadOnlyList<GameFolderEntry> folders, IEnumerable<CabRunningCheck.RunningExe> exes)
    {
        var list = exes.Where(e => e.Path is not null && e.Pid > 0).ToList();
        var used = new HashSet<int>();
        var cabs = new List<RunningCab>();
        for (var i = 0; i < folders.Count; i++)
        {
            var exe = CabLauncher.ExeIn(folders[i].Path);
            var hit = list.FirstOrDefault(e => !used.Contains(e.Pid) && CabRunningCheck.IsCabExe(Path.GetFileName(e.Path!)) && ExactExeRunningCheck.SameExe(e.Path!, exe));
            if (hit.Path is null) continue;
            used.Add(hit.Pid);
            cabs.Add(new RunningCab(i + 1, folders[i].Id, folders[i].Name, hit.Pid));
        }
        return cabs;
    }

    /// <summary>The game window of one process: visible, not owned by another window, not a tool window, not cloaked, the biggest.</summary>
    public static CabWindow? MainWindow(int pid, IEnumerable<CabWindow> windows) =>
        windows.Where(w => w.Pid == pid && w.Visible && !w.Owned && !w.Tool && !w.Cloaked && (w.Minimized || (w.Rect.W >= MinSide && w.Rect.H >= MinSide)))
            .OrderByDescending(w => w.Minimized ? 0 : w.Rect.Area).FirstOrDefault();

    public static IReadOnlyList<(RunningCab Cab, CabWindow? Window)> Match(IReadOnlyList<RunningCab> cabs, Func<int, IReadOnlyList<CabWindow>> windowsOf) =>
        cabs.Select(c => (c, MainWindow(c.Pid, windowsOf(c.Pid)))).ToList();
}
