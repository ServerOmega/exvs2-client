using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Local.Arrange;

public sealed class CabArrangeException(string message) : Exception(message);

/// <summary>[2026-11-27 arrange cabs] Per-PC tiler settings (data/cab-arrange.json). Everything is off or neutral by default.</summary>
public sealed class CabArrangeSettings
{
    public const string PrimaryMonitor = "primary";
    /// <summary>Spread: this cab takes the next free monitor.</summary>
    public const string AutoMonitor = "auto";
    /// <summary>Spread: extra cabs go to the last monitor in the order.</summary>
    public const string LastMonitor = "last";
    public const string FileName = "cab-arrange.json";
    public const int MinWait = 10, MaxWait = 300;

    /// <summary>auto (1 full, 2 side by side, 3-4 in 2x2), row (1x4), column (4x1) or spread (one cab per monitor).</summary>
    public string Layout { get; set; } = "auto";
    /// <summary>"primary" or a monitor id from the plan (e.g. \\.\DISPLAY2).</summary>
    public string Monitor { get; set; } = PrimaryMonitor;
    /// <summary>Spread: the monitor of cab 1-4 ("auto" or blank = next free monitor, primary first then left to right).</summary>
    public List<string> SpreadMap { get; set; } = new();
    /// <summary>Spread: where cabs beyond the number of monitors go ("last" = the last monitor in the order, or a monitor id).</summary>
    public string SpreadFallback { get; set; } = LastMonitor;
    /// <summary>Space between cab windows in logical pixels (0-64), scaled by the monitor's DPI.</summary>
    public int Gap { get; set; }
    /// <summary>Keep the game picture 16:9 (letterbox margins around the grid).</summary>
    public bool KeepAspect { get; set; } = true;
    /// <summary>Arrange once by itself after cabs are started from the Client (off by default).</summary>
    public bool AutoArrange { get; set; }
    /// <summary>
    /// Hide the window frame (title bar and borders) of tiled cabs, so only the game picture shows. Window style only; put
    /// back at the next arrange when turned off. [2026-11-27] On by default for new installs; a saved file keeps its value.
    /// </summary>
    public bool Borderless { get; set; } = true;
    /// <summary>
    /// [2026-11-28 Linux tiler] Cabs started through gamescope open at their tile's size (gamescope -W/-H, borderless), so
    /// only their position has to be set. Used only when the cab's gamescope settings leave the output size blank and
    /// aren't full screen. On by default; off = gamescope's own size, as before.
    /// </summary>
    public bool GamescopeTileSize { get; set; } = true;
    /// <summary>How long auto-arrange waits for the cab windows to appear and settle.</summary>
    public int WaitSeconds { get; set; } = 90;

    public CabArrangeSettings Copy() { var c = (CabArrangeSettings)MemberwiseClone(); c.SpreadMap = SpreadMap?.ToList() ?? new(); return c; }

    private static bool BadId(string? v) => v is not null && (v.Length > 64 || v.Any(char.IsControl));

    public void Validate()
    {
        var l = (Layout ?? "").Trim().ToLowerInvariant();
        if (l is not ("auto" or "row" or "column" or "spread")) throw new CabArrangeException("Pick a layout: Auto, 1×4 (one row), 4×1 (one column) or Spread across monitors.");
        Layout = l;
        Monitor = string.IsNullOrWhiteSpace(Monitor) ? PrimaryMonitor : Monitor.Trim();
        if (Monitor.Length > 64 || Monitor.Any(char.IsControl)) throw new CabArrangeException("Pick a monitor from the list.");
        SpreadMap = (SpreadMap ?? new()).Select(x => string.IsNullOrWhiteSpace(x) ? AutoMonitor : x.Trim()).ToList();
        while (SpreadMap.Count > 0 && SpreadMap[^1] == AutoMonitor) SpreadMap.RemoveAt(SpreadMap.Count - 1);
        SpreadFallback = string.IsNullOrWhiteSpace(SpreadFallback) ? LastMonitor : SpreadFallback.Trim();
        if (SpreadMap.Count > CabLayout.MaxTiles || SpreadMap.Any(BadId) || BadId(SpreadFallback)) throw new CabArrangeException("Pick a monitor from the list.");
        if (Gap is < 0 or > CabLayout.MaxGap) throw new CabArrangeException("The gap is 0–64 pixels.");
        if (WaitSeconds is < MinWait or > MaxWait) throw new CabArrangeException("The wait for cab windows is 10–300 seconds.");
    }

    public static CabArrangeSettings Load(string dataDir)
    {
        var f = Path.Combine(dataDir, FileName);
        try
        {
            if (!File.Exists(f)) return new();
            var s = JsonSerializer.Deserialize<CabArrangeSettings>(File.ReadAllText(f), ParityJson.Options) ?? new();
            try { s.Validate(); } catch (CabArrangeException) { return new(); }
            return s;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var f = Path.Combine(dataDir, FileName);
        var tmp = f + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, ParityJson.Options));
        File.Move(tmp, f, true);
    }
}

public sealed record MonitorView(string Id, int Number, bool Primary, PxRect Bounds, PxRect Work, int ScalePercent);
public sealed record PlanTile(int Slot, string Id, string Name, PxRect Rect, bool Window, string State, string Monitor);
/// <summary>A monitor drawn in the preview (all of them for Spread, otherwise the chosen one).</summary>
public sealed record ScreenView(string Id, int Number, bool Primary, PxRect Bounds, PxRect Work);
/// <summary>What the Cabs page draws: the chosen monitor, its work area and a tile per running cab (or a preview).</summary>
public sealed record ArrangePlan(string? Unsupported, string? Note, IReadOnlyList<MonitorView> Monitors, string Monitor, bool MonitorMissing,
    PxRect Bounds, PxRect Area, IReadOnlyList<ScreenView> Screens, bool Preview, IReadOnlyList<PlanTile> Tiles, int Running, int NotTiled, CabArrangeSettings Settings, ArrangeReport? Last, bool Waiting)
{
    /// <summary>[2026-12-02 item 20] Gamescope is Linux-only: the page shows its options only when this Client runs on Linux.</summary>
    public bool Gamescope { get; init; } = OperatingSystem.IsLinux();
}
public sealed record ArrangeItem(int Slot, string Name, string State, string Message);
/// <summary><see cref="Refused"/> [2026-11-30]: the press did nothing because another arrange was running or one had just run.</summary>
public sealed record ArrangeReport(DateTimeOffset At, string Why, int Moved, string Message, IReadOnlyList<ArrangeItem> Items, bool Refused = false);

/// <summary>
/// [2026-11-27 arrange cabs] The "Arrange cabs" tiler. Only cabs started from the Client's own game folders are touched
/// (exact <c>vsac29_Release.exe</c> path, same rule as the Cabs page), and only their top-level game window is moved.
/// Because this PC's graphics driver has crashed when cab windows open, close or resize, one arrange is exactly one
/// <c>SetWindowPos</c> per window, a window already in place is left alone, presses closer than
/// <see cref="Cooldown"/> are refused, and auto-arrange waits (read-only polling) until the Client has finished starting
/// cabs and every cab window has stopped changing on its own before its single pass. It never loops on resize and never
/// fights the game if it later resizes itself.
/// </summary>
public sealed class CabArranger : IDisposable
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan LaunchWaitMax = TimeSpan.FromMinutes(10);
    /// <summary>[2026-11-30 hung cab] How long one window's frame change and move may take before the tiler moves on.</summary>
    public static readonly TimeSpan PlaceTimeout = TimeSpan.FromSeconds(2);
    /// <summary>[2026-11-30] The pause before checking where a moved window really is (the move is asynchronous); tried <see cref="VerifyTries"/> times.</summary>
    public static readonly TimeSpan VerifyDelay = TimeSpan.FromMilliseconds(400);
    public const int VerifyTries = 4;
    /// <summary>Used for the page's preview when the monitors can't be read (Linux).</summary>
    public static readonly PxRect PreviewArea = new(0, 0, 1920, 1080);

    private readonly string _dataDir;
    private readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    private readonly Func<IEnumerable<CabRunningCheck.RunningExe>> _running;
    private readonly Func<bool> _launching;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly object _arrangeGate = new();
    private readonly CancellationTokenSource _life = new();
    private CabArrangeSettings _settings;
    private CancellationTokenSource? _auto;
    private DateTimeOffset _lastAt = DateTimeOffset.MinValue;
    private readonly Action<TimeSpan> _sleep;
    /// <summary>[2026-11-30] Moves still waiting on a window that didn't answer in time (that window is left alone until it finishes).</summary>
    private readonly Dictionary<nint, Task<PlaceOutcome>> _stuck = new();
    private volatile string? _busyWith;

    /// <summary>Per-window limit for the frame change and move (tests shorten it).</summary>
    public TimeSpan PlaceWait { get; set; } = PlaceTimeout;

    public ICabWindowSystem Windows { get; }
    public ArrangeReport? Last { get; private set; }
    /// <summary>The current auto-arrange wait, if any (tests await it).</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;
    public bool Waiting => !Pending.IsCompleted;

    public CabArranger(string dataDir, Func<IReadOnlyList<GameFolderEntry>> folders, ICabWindowSystem? windows = null,
        Func<IEnumerable<CabRunningCheck.RunningExe>>? running = null, Func<bool>? launching = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null, Action<string>? log = null, Action<TimeSpan>? sleep = null)
    {
        _sleep = sleep ?? Thread.Sleep;
        _dataDir = dataDir;
        _folders = folders;
        Windows = windows ?? ForThisOs();
        _running = running ?? (() => CabRunningCheck.RunningExes(CabRunningCheck.IsCabExe));
        _launching = launching ?? (() => false);
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.Now);
        _log = log ?? (_ => { });
        _settings = CabArrangeSettings.Load(dataDir);
    }

    /// <summary>Windows: Win32. Linux: the desktop's own placer (KWin script, hyprctl, swaymsg or X11), see <see cref="LinuxDesktop"/>.</summary>
    public static ICabWindowSystem ForThisOs() =>
        OperatingSystem.IsWindows() ? new WindowsCabWindows() : OperatingSystem.IsLinux() ? LinuxDesktop.Create() : new UnsupportedCabWindows();

    /// <summary>
    /// [2026-11-28 Linux tiler] The tile size (in device pixels, as gamescope -W/-H want them; no window frame) the cab in <paramref name="folderId"/> will get
    /// when it starts together with <paramref name="starting"/> and the cabs already running, for gamescope's -W/-H. Same
    /// layout, monitor and order as Arrange now. Null when the setting is off, no monitor can be read, or it isn't cab 1-4.
    /// </summary>
    public (int W, int H)? LaunchTileSize(string folderId, IEnumerable<string>? starting = null)
    {
        var s = Settings;
        if (!s.GamescopeTileSize) return null;
        try
        {
            var folders = _folders();
            var running = CabWindowMatch.RunningCabs(folders, _running()).Select(c => c.Id);
            var ids = new HashSet<string>(running.Concat(starting ?? Array.Empty<string>()).Append(folderId), StringComparer.Ordinal);
            var order = folders.Where(f => ids.Contains(f.Id)).Select(f => f.Id).Take(CabLayout.MaxTiles).ToList();
            var slot = order.IndexOf(folderId);
            if (slot < 0) return null;
            var monitors = Windows.Monitors();
            if (monitors.Count == 0) return null;
            if (TileOn(s, monitors, order.Count, slot) is not { } t) return null;
            // gamescope's -W/-H are device pixels; the tiles are in the desktop's logical pixels (KWin, Hyprland, Sway)
            var scale = Windows is X11CabWindows || OperatingSystem.IsWindows() ? 1.0 : t.Monitor.Scale is > 0 and < 8 ? t.Monitor.Scale : 1.0;
            int w = (int)Math.Round(t.Rect.W * scale), h = (int)Math.Round(t.Rect.H * scale);
            return w >= CabWindowMatch.MinSide && h >= CabWindowMatch.MinSide ? (w, h) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    /// <summary>Pure: the borderless tile of cab number <paramref name="slot"/> (0-based) of <paramref name="count"/>.</summary>
    public static PxRect? TileFor(CabArrangeSettings s, IReadOnlyList<CabMonitor> monitors, int count, int slot) => TileOn(s, monitors, count, slot)?.Rect;

    /// <summary>Pure: that tile and the monitor it is on.</summary>
    public static (PxRect Rect, CabMonitor Monitor)? TileOn(CabArrangeSettings s, IReadOnlyList<CabMonitor> monitors, int count, int slot)
    {
        if (count <= 0 || slot < 0 || slot >= count || monitors.Count == 0) return null;
        var kind = CabLayout.ParseKind(s.Layout);
        if (kind == CabLayoutKind.Spread)
        {
            var sp = CabLayout.Spread(monitors, count, s.SpreadMap, s.SpreadFallback, s.Gap, s.KeepAspect, Insets.Zero, out _);
            return slot < sp.Count ? sp[slot] : null;
        }
        var mon = CabLayout.Pick(monitors, s.Monitor, out _);
        if (mon is null) return null;
        var tiles = CabLayout.Tiles(mon.Work, count, kind, CabLayout.GapPx(s.Gap, mon.Scale), s.KeepAspect, Insets.Zero);
        return slot < tiles.Count ? (tiles[slot], mon) : null;
    }

    public CabArrangeSettings Settings { get { lock (_gate) return _settings.Copy(); } }

    public CabArrangeSettings Save(CabArrangeSettings s)
    {
        var copy = s.Copy();
        copy.Validate();
        lock (_gate) { copy.Save(_dataDir); _settings = copy; }
        if (!copy.AutoArrange) CancelAuto();
        return copy.Copy();
    }

    private sealed record Layout(CabMonitor? Monitor, bool Missing, PxRect Bounds, PxRect Area, IReadOnlyList<(RunningCab Cab, CabWindow? Window)> Cabs,
        IReadOnlyList<PxRect> Tiles, IReadOnlyList<string> TileMonitors, IReadOnlyList<CabMonitor> Screens, int Running, bool Preview);

    private Layout Compute(CabArrangeSettings s, IReadOnlyList<CabMonitor> monitors, bool preview)
    {
        var mon = CabLayout.Pick(monitors, s.Monitor, out var missing);
        var folders = _folders();
        var running = Windows.Unsupported is null ? CabWindowMatch.RunningCabs(folders, _running()) : Array.Empty<RunningCab>();
        var cabs = CabWindowMatch.Match(running.Take(CabLayout.MaxTiles).ToList(), Windows.WindowsOf);
        var frame = cabs.Select(c => c.Window).FirstOrDefault(w => w is not null && !w.Minimized) is { } first ? Windows.FrameAfter(first, s.Borderless) : Insets.Zero;
        var area = mon?.Work ?? PreviewArea;
        var count = cabs.Count;
        var isPreview = false;
        if (count == 0 && preview) { count = Math.Clamp(folders.Count, 1, CabLayout.MaxTiles); isPreview = true; }
        var kind = CabLayout.ParseKind(s.Layout);
        if (kind == CabLayoutKind.Spread && monitors.Count > 0)
        {
            var spread = CabLayout.Spread(monitors, count, s.SpreadMap, s.SpreadFallback, s.Gap, s.KeepAspect, frame, out var spreadMissing);
            var order = CabLayout.DefaultOrder(monitors);
            return new Layout(mon, spreadMissing, Union(order.Select(m => m.Bounds)), area, cabs, spread.Select(x => x.Rect).ToList(), spread.Select(x => x.Monitor.Id).ToList(), order, running.Count, isPreview);
        }
        // Spread with no readable monitors (Linux preview) falls back to the Auto grid on one virtual screen
        var tiles = CabLayout.Tiles(area, count, kind == CabLayoutKind.Spread ? CabLayoutKind.Auto : kind, CabLayout.GapPx(s.Gap, mon?.Scale ?? 1.0), s.KeepAspect, frame);
        var screens = mon is null ? Array.Empty<CabMonitor>() : new[] { mon };
        return new Layout(mon, missing, mon?.Bounds ?? PreviewArea, area, cabs, tiles, tiles.Select(_ => mon?.Id ?? "").ToList(), screens, running.Count, isPreview);
    }

    private static PxRect Union(IEnumerable<PxRect> rects)
    {
        var l = rects.ToList();
        if (l.Count == 0) return PreviewArea;
        int x = l.Min(r => r.X), y = l.Min(r => r.Y), r2 = l.Max(r => r.Right), b = l.Max(r => r.Bottom);
        return new PxRect(x, y, r2 - x, b - y);
    }

    private static bool CoversMonitor(CabWindow w, IReadOnlyList<CabMonitor> monitors) => !w.HasCaption && monitors.Any(m => m.Bounds.Near(w.Rect, 1));

    // [2026-11-30] the plan uses the "Not responding" flag read with the window (no ping), so drawing the page never waits
    private string StateOf(CabWindow? w, IReadOnlyList<CabMonitor> monitors) =>
        w is null ? "no-window" : w.Hung ? "not-responding" : w.Minimized ? "minimized" : w.Maximized ? "maximized" : CoversMonitor(w, monitors) && !Windows.FrameRemovedByUs(w) ? "fullscreen" : "window";

    /// <summary>Read-only: what Arrange now would do. Nothing is moved.</summary>
    public ArrangePlan Plan()
    {
        var s = Settings;
        var monitors = Windows.Monitors();
        var l = Compute(s, monitors, preview: true);
        var folders = _folders();
        var tiles = new List<PlanTile>();
        for (var i = 0; i < l.Tiles.Count; i++)
        {
            if (l.Preview)
            {
                var f = i < folders.Count ? folders[i] : null;
                tiles.Add(new PlanTile(i + 1, f?.Id ?? "", f?.Name ?? $"Cab {i + 1}", l.Tiles[i], false, "preview", l.TileMonitors[i]));
                continue;
            }
            var (cab, w) = l.Cabs[i];
            tiles.Add(new PlanTile(cab.Slot, cab.Id, cab.Name, l.Tiles[i], w is not null, StateOf(w, monitors), l.TileMonitors[i]));
        }
        var views = monitors.Select(m => new MonitorView(m.Id, m.Number, m.Primary, m.Bounds, m.Work, (int)Math.Round(m.Scale * 100))).ToList();
        var screens = l.Screens.Count > 0 ? l.Screens.Select(m => new ScreenView(m.Id, m.Number, m.Primary, m.Bounds, m.Work)).ToList()
            : new List<ScreenView> { new("", 1, true, PreviewArea, PreviewArea) };
        return new ArrangePlan(Windows.Unsupported, Windows.Note, views, l.Monitor?.Id ?? CabArrangeSettings.PrimaryMonitor, l.Missing, l.Bounds, l.Area, screens, l.Preview,
            tiles, l.Running, Math.Max(0, l.Running - CabLayout.MaxTiles), s, Last, Waiting);
    }

    /// <summary>
    /// One pass: each cab window that isn't already in its tile gets exactly one move. <paramref name="force"/> skips the
    /// press cooldown (auto-arrange after its own wait).
    /// </summary>
    public ArrangeReport ArrangeNow(string why = "manual", bool force = false)
    {
        if (Windows.Unsupported is { } no) return Report(why, 0, no, Array.Empty<ArrangeItem>(), keep: false);
        if (!Monitor.TryEnter(_arrangeGate))
        {
            // [2026-11-30] say what it is waiting on, and log it, instead of a silent refusal
            var msg = _busyWith is { } n ? $"Still arranging the cab windows (waiting on {n}). Try again in a moment." : "Already arranging the cab windows.";
            return Report(why, 0, msg, Array.Empty<ArrangeItem>(), keep: false, log: true, refused: true);
        }
        try
        {
            var now = _now();
            if (!force && now - _lastAt < Cooldown) return Report(why, 0, "The cab windows were just arranged. Wait a moment before arranging again.", Array.Empty<ArrangeItem>(), keep: false, log: true, refused: true);
            var s = Settings;
            var monitors = Windows.Monitors();
            var l = Compute(s, monitors, preview: false);
            if (l.Monitor is null) return Report(why, 0, "No monitor was found.", Array.Empty<ArrangeItem>(), keep: false, log: true);
            if (l.Cabs.Count == 0) return Report(why, 0, "No cabs from your game folders are running.", Array.Empty<ArrangeItem>(), keep: false, log: true);
            _lastAt = now;
            var items = new ArrangeItem[l.Cabs.Count];
            var sent = new List<(int I, RunningCab Cab, CabWindow W, PxRect Target)>();
            for (var i = 0; i < l.Cabs.Count; i++)
            {
                var (cab, w) = l.Cabs[i];
                var target = l.Tiles[i];
                var state = StateOf(w, monitors);
                if (w is null) { items[i] = new(cab.Slot, cab.Name, "skipped", "Its window isn't open yet."); continue; }
                if (state == "minimized") { items[i] = new(cab.Slot, cab.Name, "skipped", "Minimized: restore it, then arrange again."); continue; }
                if (state == "maximized") { items[i] = new(cab.Slot, cab.Name, "skipped", "Maximized: un-maximize it, then arrange again."); continue; }
                if (state == "fullscreen") { items[i] = new(cab.Slot, cab.Name, "skipped", "It fills the whole screen (full screen or the game's own borderless mode). Turn on Windowed and turn off Borderless window in its Graphics settings to tile it."); continue; }
                var frameOk = s.Borderless ? (!w.HasCaption || Windows.FrameRemovedByUs(w)) : !Windows.FrameRemovedByUs(w);
                if (frameOk && w.Rect.Near(target, 1)) { items[i] = new(cab.Slot, cab.Name, "in-place", "Already in place."); continue; }
                if (state == "not-responding" || !Windows.Responding(w)) { items[i] = new(cab.Slot, cab.Name, "not-responding", NotRespondingText); continue; }
                _busyWith = cab.Name;
                var (r, waitedOut) = PlaceBounded(w, target, s.Borderless);
                _busyWith = null;
                items[i] = r switch
                {
                    PlaceOutcome.Moved => new(cab.Slot, cab.Name, "moved", "Moved."),
                    PlaceOutcome.Gone => new(cab.Slot, cab.Name, "skipped", "Its window closed meanwhile."),
                    PlaceOutcome.NotResponding when waitedOut == WaitedOut.Now =>
                        new(cab.Slot, cab.Name, "not-responding", $"It didn't answer within {(int)Math.Ceiling(PlaceWait.TotalSeconds)} seconds, so the Client moved on. It may still move when it responds."),
                    PlaceOutcome.NotResponding when waitedOut == WaitedOut.Before =>
                        new(cab.Slot, cab.Name, "not-responding", "The last arrange is still waiting on this window, so it was left alone."),
                    PlaceOutcome.NotResponding => new(cab.Slot, cab.Name, "not-responding", NotRespondingText),
                    _ => new(cab.Slot, cab.Name, "failed", OperatingSystem.IsWindows() ? "Windows didn't move this window." : LinuxArrangeText.Failed),
                };
                if (r == PlaceOutcome.Moved) sent.Add((i, cab, w, target));
            }
            var moved = Verify(sent, items);
            var list = items.ToList();
            if (l.Running > CabLayout.MaxTiles) list.Add(new(0, "", "skipped", "Only cabs 1–4 are tiled; the others were left where they are."));
            var trouble = items.Count(x => x.State is "not-responding" or "failed" or "pending");
            var msg2 = trouble > 0
                ? (moved == 0 ? "No cab window was moved. See each cab below." : $"Arranged {moved} of {moved + trouble} cab windows. See each cab for the others.")
                : moved == 0 ? "Nothing needed moving." : moved == 1 ? "Arranged 1 cab window." : $"Arranged {moved} cab windows.";
            if (l.Missing) msg2 += CabLayout.ParseKind(s.Layout) == CabLayoutKind.Spread ? " A saved monitor isn't connected, so its cab took the next free monitor." : " The saved monitor isn't connected, so the primary monitor was used.";
            return Report(why, moved, msg2, list, keep: true);
        }
        finally { _busyWith = null; Monitor.Exit(_arrangeGate); }
    }

    public const string NotRespondingText = "Not responding: left alone so arranging doesn't wait on it. Arrange again once it responds.";

    private enum WaitedOut { No, Now, Before }

    /// <summary>
    /// [2026-11-30 hung cab] One window's frame change and move on its own short-lived background thread, waited for at
    /// most <see cref="PlaceWait"/>. A window that doesn't answer in time no longer holds the arrange lock: the tiler moves
    /// on to the next cab, and that window is left alone until the stuck call returns (it can't be cancelled; it ends
    /// when the window answers or closes).
    /// </summary>
    private (PlaceOutcome, WaitedOut) PlaceBounded(CabWindow w, PxRect target, bool borderless)
    {
        lock (_stuck)
        {
            if (_stuck.TryGetValue(w.Handle, out var old))
            {
                if (!old.IsCompleted) return (PlaceOutcome.NotResponding, WaitedOut.Before);
                _stuck.Remove(w.Handle);
            }
        }
        var done = new TaskCompletionSource<PlaceOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { done.TrySetResult(Windows.Place(w, target, borderless)); }
            catch (Exception ex) { _log($"Arrange cabs: moving a window failed: {ex.Message}"); done.TrySetResult(PlaceOutcome.Failed); }
        }) { IsBackground = true, Name = "arrange-cab-window" };
        t.Start();
        if (done.Task.Wait(PlaceWait)) return (done.Task.Result, WaitedOut.No);
        lock (_stuck) _stuck[w.Handle] = done.Task;
        return (PlaceOutcome.NotResponding, WaitedOut.Now);
    }

    /// <summary>
    /// [2026-11-30] Where did each moved window really end up? The move is asynchronous, so look a few times. "Moved" only
    /// when it is in its tile (or its position can't be read); otherwise say so. Returns the number really moved.
    /// </summary>
    private int Verify(List<(int I, RunningCab Cab, CabWindow W, PxRect Target)> sent, ArrangeItem[] items)
    {
        if (sent.Count == 0) return 0;
        var open = sent.ToList();
        var last = new Dictionary<int, PxRect?>();
        for (var k = 0; k < VerifyTries && open.Count > 0; k++)
        {
            _sleep(VerifyDelay);
            foreach (var x in open.ToList())
            {
                var at = Windows.RectNow(x.W);
                last[x.I] = at;
                if (at is null || at.Value.Near(x.Target, 2)) open.Remove(x);
            }
        }
        foreach (var x in open)
        {
            var at = last[x.I]!.Value;
            items[x.I] = Windows.Responding(x.W)
                ? new(x.Cab.Slot, x.Cab.Name, "failed", $"The move was accepted, but the window isn't in its tile (it's at {at.X}, {at.Y}, {at.W}×{at.H}). The game may have put it back.")
                : new(x.Cab.Slot, x.Cab.Name, "pending", "Sent the move, but the window hasn't applied it yet (not responding). It may move when it answers.");
        }
        return sent.Count - open.Count;
    }

    private ArrangeReport Report(string why, int moved, string message, IReadOnlyList<ArrangeItem> items, bool keep, bool log = false, bool refused = false)
    {
        var r = new ArrangeReport(_now(), why, moved, message, items, refused);
        if (keep) Last = r;
        if (keep || log)
            _log($"Arrange cabs ({why}): {message}" + (items.Count > 0 ? " " + string.Join("; ", items.Where(x => x.Slot > 0).Select(x => $"cab {x.Slot} {x.State}")) : ""));
        return r;
    }

    /// <summary>
    /// The Client started cabs. With auto-arrange on, wait (read-only) until starting is over and every cab window has
    /// settled, then arrange once. A newer call replaces a pending wait (debounce), so a batch of starts gives one pass.
    /// </summary>
    public void CabsStarted()
    {
        if (!Settings.AutoArrange || Windows.Unsupported is not null) return;
        CancellationTokenSource cts;
        lock (_gate)
        {
            _auto?.Cancel();
            _auto?.Dispose();
            _auto = cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        }
        var token = cts.Token;
        Pending = Task.Run(async () =>
        {
            try { await AutoAsync(token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log("Arrange cabs (auto) stopped: " + ex.Message); }
        });
    }

    public void CancelAuto() { lock (_gate) { _auto?.Cancel(); } }

    private async Task AutoAsync(CancellationToken ct)
    {
        await _delay(Debounce, ct);
        var launchUntil = _now() + LaunchWaitMax;
        while (_launching() && _now() < launchUntil) await _delay(Poll, ct);   // the Client starts cabs one at a time: let it finish
        var s = Settings;
        var deadline = _now() + TimeSpan.FromSeconds(s.WaitSeconds);
        var seen = new Dictionary<nint, (PxRect Rect, DateTimeOffset Since)>();
        var timedOut = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var cabs = CabWindowMatch.Match(CabWindowMatch.RunningCabs(_folders(), _running()).Take(CabLayout.MaxTiles).ToList(), Windows.WindowsOf);
            if (cabs.Count == 0) { _log("Arrange cabs (auto): no cabs from your game folders are running."); return; }
            var now = _now();
            var settled = true;
            foreach (var (_, w) in cabs)
            {
                if (w is null) { settled = false; continue; }
                if (w.Hung) { settled = false; continue; }   // [2026-11-30] still loading or frozen: wait, then the pass leaves it alone if it still is
                if (w.Minimized) continue;
                if (!seen.TryGetValue(w.Handle, out var was) || !was.Rect.Equals(w.Rect)) { seen[w.Handle] = (w.Rect, now); settled = false; continue; }
                if (now - was.Since < Settle) settled = false;
            }
            if (settled) break;
            if (now >= deadline) { timedOut = true; break; }
            await _delay(Poll, ct);
        }
        if (!Settings.AutoArrange) return;
        var r = ArrangeNow(timedOut ? "auto, after waiting" : "auto", force: true);
        if (timedOut) _log($"Arrange cabs (auto): stopped waiting after {s.WaitSeconds} s; cabs without a window were left out.");
        _ = r;
    }

    /// <summary>[2026-11-27] The Client window's Arrange cabs button: (enabled, tooltip).</summary>
    public (bool Enabled, string Help) WindowButton() =>
        Windows.Unsupported is { } no ? (false, no) : (true, "Tiles the cab windows (cabs 1–4) with the layout saved on Cabs › Arrange windows. Each window is moved once.");

    /// <summary>[2026-11-27] One line for the Client window, plus a line per cab (the same texts as the web UI).</summary>
    public static IReadOnlyList<string> Lines(ArrangeReport r) =>
        new[] { r.Message }.Concat(r.Items.Select(x => x.Slot > 0 ? $"Cab {x.Slot} ({x.Name}): {x.Message}" : x.Message)).ToList();

    public void Dispose()
    {
        _life.Cancel();
        lock (_gate) { _auto?.Dispose(); _auto = null; }
        _life.Dispose();
    }
}
