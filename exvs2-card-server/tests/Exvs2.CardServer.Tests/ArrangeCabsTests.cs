using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Arrange;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-27] Arrange cabs: layout math (1-4 cabs, layouts, monitors, DPI, 16:9, gaps), which windows belong to which
/// cab, and the arranger's one-move-per-window rules. Every window and process here is a fake; nothing is moved.
/// </summary>
public class ArrangeCabsTests
{
    // ---------------- layout math ----------------

    [Theory]
    [InlineData(CabLayoutKind.Auto, 1, 1, 1)]
    [InlineData(CabLayoutKind.Auto, 2, 2, 1)]
    [InlineData(CabLayoutKind.Auto, 3, 2, 2)]
    [InlineData(CabLayoutKind.Auto, 4, 2, 2)]
    [InlineData(CabLayoutKind.Row, 4, 4, 1)]
    [InlineData(CabLayoutKind.Row, 3, 3, 1)]
    [InlineData(CabLayoutKind.Column, 4, 1, 4)]
    [InlineData(CabLayoutKind.Column, 2, 1, 2)]
    [InlineData(CabLayoutKind.Auto, 0, 0, 0)]
    [InlineData(CabLayoutKind.Auto, 9, 2, 2)]   // more than 4: still only 4 tiles
    public void Grid_shapes(CabLayoutKind kind, int count, int cols, int rows) => Assert.Equal((cols, rows), CabLayout.Grid(kind, count));

    private static readonly PxRect FullHd = new(0, 0, 1920, 1080);

    [Fact]
    public void One_cab_fills_the_work_area_at_16_9_and_leaves_the_taskbar()
    {
        var work = new PxRect(0, 0, 1920, 1040);   // 40 px taskbar at the bottom
        var t = Assert.Single(CabLayout.Tiles(work, 1, CabLayoutKind.Auto, 0, keepAspect: true));
        Assert.Equal(new PxRect(36, 0, 1848, 1040), t);
        Assert.True(work.Contains(t));
    }

    [Fact]
    public void Two_cabs_side_by_side_letterboxed()
    {
        var t = CabLayout.Tiles(FullHd, 2, CabLayoutKind.Auto, 0, true);
        Assert.Equal(new[] { new PxRect(0, 270, 960, 540), new PxRect(960, 270, 960, 540) }, t);
    }

    [Fact]
    public void Three_cabs_2x2_with_the_third_centred_on_the_bottom_row()
    {
        var t = CabLayout.Tiles(FullHd, 3, CabLayoutKind.Auto, 0, true);
        Assert.Equal(new[] { new PxRect(0, 0, 960, 540), new PxRect(960, 0, 960, 540), new PxRect(480, 540, 960, 540) }, t);
    }

    [Fact]
    public void Four_cabs_2x2_with_a_gap()
    {
        var t = CabLayout.Tiles(FullHd, 4, CabLayoutKind.Auto, 8, true);
        Assert.Equal(new[] { new PxRect(4, 0, 952, 536), new PxRect(964, 0, 952, 536), new PxRect(4, 544, 952, 536), new PxRect(964, 544, 952, 536) }, t);
    }

    [Fact]
    public void Row_and_column_layouts()
    {
        var row = CabLayout.Tiles(FullHd, 4, CabLayoutKind.Row, 0, true);
        Assert.Equal(new[] { 0, 480, 960, 1440 }, row.Select(r => r.X));
        Assert.All(row, r => Assert.Equal((480, 270, 405), (r.W, r.H, r.Y)));
        var col = CabLayout.Tiles(FullHd, 4, CabLayoutKind.Column, 0, true);
        Assert.Equal(new[] { 0, 270, 540, 810 }, col.Select(r => r.Y));
        Assert.All(col, r => Assert.Equal((480, 270, 720), (r.W, r.H, r.X)));
    }

    [Fact]
    public void Without_keep_aspect_the_cells_fill_the_area()
    {
        var t = CabLayout.Tiles(new PxRect(0, 0, 2560, 1400), 4, CabLayoutKind.Auto, 0, false);
        Assert.Equal(new[] { new PxRect(0, 0, 1280, 700), new PxRect(1280, 0, 1280, 700), new PxRect(0, 700, 1280, 700), new PxRect(1280, 700, 1280, 700) }, t);
    }

    [Fact]
    public void Window_frame_is_outside_the_16_9_picture()
    {
        var frame = new Insets(8, 31, 8, 8);
        foreach (var n in new[] { 1, 2, 3, 4 })
            foreach (var t in CabLayout.Tiles(new PxRect(0, 0, 2560, 1392), n, CabLayoutKind.Auto, 0, true, frame))
            {
                var (pw, ph) = (t.W - frame.Horizontal, t.H - frame.Vertical);
                Assert.InRange(Math.Abs(pw * 9 - ph * 16), 0, 16);   // within a pixel of 16:9
            }
    }

    public static IEnumerable<object[]> Monitors() => new[]
    {
        new object[] { new PxRect(0, 0, 1920, 1040) },
        new object[] { new PxRect(1920, 0, 2560, 1400) },        // second monitor to the right
        new object[] { new PxRect(-2560, -200, 2560, 1392) },    // monitor to the left and above (negative coordinates)
        new object[] { new PxRect(0, 48, 3440, 1392) },          // ultrawide with a top taskbar
        new object[] { new PxRect(0, 0, 1080, 1880) },           // portrait
    };

    [Theory]
    [MemberData(nameof(Monitors))]
    public void Every_layout_stays_inside_the_work_area_without_overlaps(PxRect work)
    {
        foreach (var kind in Enum.GetValues<CabLayoutKind>())
            foreach (var gap in new[] { 0, 6, 24 })
                for (var n = 1; n <= 4; n++)
                {
                    var tiles = CabLayout.Tiles(work, n, kind, gap, true);
                    Assert.Equal(n, tiles.Count);
                    foreach (var t in tiles)
                    {
                        Assert.True(work.Contains(t), $"{kind} {n} gap {gap}: {t} outside {work}");
                        Assert.InRange(Math.Abs(t.W * 9 - t.H * 16), 0, 16);
                    }
                    for (var i = 0; i < n; i++)
                        for (var j = i + 1; j < n; j++)
                        {
                            var (a, b) = (tiles[i], tiles[j]);
                            var overlap = a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;
                            Assert.False(overlap, $"{kind} {n}: {a} overlaps {b}");
                            if (gap > 0) Assert.True(b.X - a.Right >= gap || a.X - b.Right >= gap || b.Y - a.Bottom >= gap || a.Y - b.Bottom >= gap, $"{kind} {n} gap {gap}: {a} {b}");
                        }
                }
    }

    [Fact]
    public void Gap_scales_with_dpi_and_is_clamped()
    {
        Assert.Equal(8, CabLayout.GapPx(8, 1.0));
        Assert.Equal(12, CabLayout.GapPx(8, 1.5));
        Assert.Equal(16, CabLayout.GapPx(8, 2.0));
        Assert.Equal(64, CabLayout.GapPx(500, 1.0));
        Assert.Equal(0, CabLayout.GapPx(-5, 1.5));
        Assert.Equal(8, CabLayout.GapPx(8, double.NaN));
    }

    [Fact]
    public void Picks_the_saved_monitor_or_falls_back_to_primary()
    {
        var a = new CabMonitor(@"\\.\DISPLAY1", 1, FullHd, FullHd, 1.0, false);
        var b = new CabMonitor(@"\\.\DISPLAY2", 2, new PxRect(1920, 0, 2560, 1440), new PxRect(1920, 0, 2560, 1400), 1.5, true);
        var list = new[] { a, b };
        Assert.Same(b, CabLayout.Pick(list, "primary", out var f1)); Assert.False(f1);
        Assert.Same(a, CabLayout.Pick(list, @"\\.\display1", out var f2)); Assert.False(f2);
        Assert.Same(b, CabLayout.Pick(list, @"\\.\DISPLAY9", out var f3)); Assert.True(f3);
        Assert.Null(CabLayout.Pick(Array.Empty<CabMonitor>(), "primary", out _));
        Assert.Equal(CabLayoutKind.Row, CabLayout.ParseKind("1x4"));
        Assert.Equal(CabLayoutKind.Column, CabLayout.ParseKind("column"));
        Assert.Equal(CabLayoutKind.Auto, CabLayout.ParseKind("anything"));
    }

    // ---------------- window matching ----------------

    private static (string Root, List<GameFolderEntry> Folders) Folders(int n = 4)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-arrange-" + Guid.NewGuid().ToString("n")[..10]);
        var names = new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3", "EXVS2IB_V29_P4" };
        var list = names.Take(n).Select((d, i) => new GameFolderEntry { Id = "id" + (i + 1), Name = "Cab " + (i + 1), Path = ParityFixtures.GameFolder(root, d) }).ToList();
        return (root, list);
    }

    private static CabRunningCheck.RunningExe Exe(int pid, string? path) => new(pid, path);

    [Fact]
    public void Only_processes_running_from_our_own_cab_folders_count()
    {
        var (root, folders) = Folders(3);
        var exes = new[]
        {
            Exe(10, CabLauncher.ExeIn(folders[1].Path)),                                       // cab 2
            Exe(11, CabLauncher.ExeIn(folders[0].Path)),                                       // cab 1
            Exe(12, null),                                                                     // path unknown: never touched
            Exe(13, Path.Combine(folders[0].Path, "vsac29_Release_LM.exe")),                   // the game LM in cab 1's folder
            Exe(14, Path.Combine(root, "EXVS2IB_V29_P2X", ExactExeRunningCheck.CabExe)),       // a look-alike folder we don't own
            Exe(15, Path.Combine(root, "Other", ExactExeRunningCheck.CabExe)),
        };
        var cabs = CabWindowMatch.RunningCabs(folders, exes);
        Assert.Equal(new[] { (1, 11), (2, 10) }, cabs.Select(c => (c.Slot, c.Pid)));
        Assert.Equal(new[] { "Cab 1", "Cab 2" }, cabs.Select(c => c.Name));
    }

    [Fact]
    public void Main_window_is_the_biggest_visible_top_level_window_of_that_process()
    {
        var wins = new[]
        {
            new CabWindow(1, 50, new PxRect(0, 0, 1280, 720), Insets.Zero),
            new CabWindow(2, 50, new PxRect(0, 0, 1920, 1080), Insets.Zero, Visible: false),     // hidden
            new CabWindow(3, 50, new PxRect(0, 0, 1900, 1000), Insets.Zero, Owned: true),        // a dialog owned by the game window
            new CabWindow(4, 50, new PxRect(0, 0, 1900, 1000), Insets.Zero, Tool: true),
            new CabWindow(5, 50, new PxRect(0, 0, 1900, 1000), Insets.Zero, Cloaked: true),
            new CabWindow(6, 50, new PxRect(0, 0, 40, 40), Insets.Zero),                          // IME / helper
            new CabWindow(7, 51, new PxRect(0, 0, 2560, 1440), Insets.Zero),                      // another process
        };
        Assert.Equal((nint)1, CabWindowMatch.MainWindow(50, wins)!.Handle);
        Assert.Null(CabWindowMatch.MainWindow(52, wins));
    }

    // ---------------- arranger with a fake window system ----------------

    private sealed class FakeWindows : ICabWindowSystem
    {
        public string? Unsupported { get; set; }
        public string? Note => null;
        public List<CabMonitor> Mons = new() { new CabMonitor(@"\\.\DISPLAY1", 1, new PxRect(0, 0, 1920, 1080), new PxRect(0, 0, 1920, 1040), 1.0, true) };
        public readonly Dictionary<int, List<CabWindow>> ByPid = new();
        public readonly List<(nint Handle, int Pid, PxRect To, bool Borderless)> Placed = new();
        public readonly HashSet<nint> Frameless = new();
        public readonly List<int> Listed = new();
        // [2026-11-30 hung cab] windows whose program isn't answering, a Place that blocks until released, and a game that puts its window back
        public readonly HashSet<nint> Hung = new();
        public readonly Dictionary<nint, ManualResetEventSlim> BlockPlace = new();
        public readonly Dictionary<nint, PxRect> PutBack = new();
        public readonly HashSet<nint> HangAfterMove = new();
        public bool ReadRects;
        public volatile bool Waiting;
        public IReadOnlyList<CabMonitor> Monitors() => Mons;
        public bool Responding(CabWindow w) { lock (ByPid) return !Hung.Contains(w.Handle); }
        public PxRect? RectNow(CabWindow w)
        {
            if (!ReadRects) return null;
            lock (ByPid) return PutBack.TryGetValue(w.Handle, out var b) ? b : ByPid.TryGetValue(w.Pid, out var l) ? l.FirstOrDefault(x => x.Handle == w.Handle)?.Rect : null;
        }
        public IReadOnlyList<CabWindow> WindowsOf(int pid) { lock (Listed) Listed.Add(pid); lock (ByPid) return ByPid.TryGetValue(pid, out var l) ? l.ToList() : new List<CabWindow>(); }
        public Insets FrameAfter(CabWindow w, bool borderless) => borderless ? Insets.Zero : w.Frame;
        public bool FrameRemovedByUs(CabWindow w) => Frameless.Contains(w.Handle);
        public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
        {
            ManualResetEventSlim? gate;
            lock (ByPid) BlockPlace.TryGetValue(w.Handle, out gate);
            if (gate is not null) { Waiting = true; gate.Wait(); Waiting = false; }   // like SetWindowLongPtr waiting on a frozen window
            lock (ByPid)
            {
                Placed.Add((w.Handle, w.Pid, visible, borderless));
                if (borderless) Frameless.Add(w.Handle); else Frameless.Remove(w.Handle);
                var l = ByPid[w.Pid];
                l[l.FindIndex(x => x.Handle == w.Handle)] = w with { Rect = visible, Frame = borderless ? Insets.Zero : w.Frame, HasCaption = !borderless };
                if (HangAfterMove.Contains(w.Handle)) { Hung.Add(w.Handle); PutBack[w.Handle] = w.Rect; }
            }
            return PlaceOutcome.Moved;
        }
        public void Show(int pid, nint h, PxRect r, bool minimized = false, bool maximized = false, bool caption = true)
        { lock (ByPid) ByPid[pid] = new() { new CabWindow(h, pid, r, Insets.Zero, Minimized: minimized, Maximized: maximized, HasCaption: caption, Hung: Hung.Contains(h)) }; }
        public void SetHung(int pid, nint h, bool hung)
        {
            lock (ByPid)
            {
                if (hung) Hung.Add(h); else Hung.Remove(h);
                if (ByPid.TryGetValue(pid, out var l)) { var i = l.FindIndex(x => x.Handle == h); if (i >= 0) l[i] = l[i] with { Hung = hung }; }
            }
        }
    }

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(-8));
        public Task Delay(TimeSpan t, CancellationToken ct) { ct.ThrowIfCancellationRequested(); Now += t; return Task.CompletedTask; }
    }

    private static (CabArranger A, FakeWindows W, Clock C, List<CabRunningCheck.RunningExe> Exes, List<GameFolderEntry> Folders) Arranger(int folders = 4, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<bool>? launching = null, Clock? clock = null, List<string>? log = null)
    {
        var (root, list) = Folders(folders);
        var w = new FakeWindows();
        var c = clock ?? new Clock();
        var exes = new List<CabRunningCheck.RunningExe>();
        var a = new CabArranger(Path.Combine(root, "data"), () => list, w, () => { lock (exes) return exes.ToList(); }, launching, delay ?? c.Delay, () => c.Now,
            log: m => { if (log is not null) lock (log) log.Add(m); }, sleep: _ => { });
        return (a, w, c, exes, list);
    }

    [Fact]
    public void Defaults_are_off_and_settings_round_trip()
    {
        var (a, _, _, _, _) = Arranger();
        var s = a.Settings;
        // [2026-11-27] borderless is on for new installs; auto-arrange stays off
        Assert.Equal(("auto", "primary", 0, true, false, true, 90), (s.Layout, s.Monitor, s.Gap, s.KeepAspect, s.AutoArrange, s.Borderless, s.WaitSeconds));
        s.Layout = "ROW"; s.Gap = 12; s.AutoArrange = true;
        a.Save(s);
        Assert.Equal(("row", 12, true), (a.Settings.Layout, a.Settings.Gap, a.Settings.AutoArrange));
        foreach (var bad in new Action<CabArrangeSettings>[] { x => x.Layout = "3x3", x => x.Gap = 65, x => x.WaitSeconds = 5, x => x.Monitor = new string('x', 80) })
        {
            var b = a.Settings; bad(b);
            Assert.Throws<CabArrangeException>(() => a.Save(b));
        }
        Assert.Equal("row", a.Settings.Layout);   // a refused save changes nothing
        var merged = ClientArrange.Merge(a.Settings, new ClientArrange.SettingsBody { Gap = 4 });
        Assert.Equal(("row", 4, true), (merged.Layout, merged.Gap, merged.AutoArrange));
    }

    [Fact]
    public void Arrange_now_moves_each_cab_window_once_and_never_another_process()
    {
        var (a, w, c, exes, f) = Arranger();
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(200, CabLauncher.ExeIn(f[1].Path)));
        exes.Add(Exe(900, Path.Combine(Path.GetTempPath(), "elsewhere", ExactExeRunningCheck.CabExe)));
        w.Show(100, 1, new PxRect(10, 10, 1280, 720));
        w.Show(200, 2, new PxRect(50, 50, 1280, 720));
        w.Show(900, 9, new PxRect(0, 0, 800, 450));

        var r = a.ArrangeNow();
        Assert.Equal(2, r.Moved);
        Assert.Equal(new[] { ((nint)1, new PxRect(0, 250, 960, 540)), ((nint)2, new PxRect(960, 250, 960, 540)) }, w.Placed.Select(p => (p.Handle, p.To)));
        Assert.DoesNotContain(900, w.Listed);              // a vsac29_Release.exe outside our folders is never even looked at

        // a second press right away is refused (no burst of resizes)
        var again = a.ArrangeNow();
        Assert.Contains("just arranged", again.Message);
        Assert.Equal(2, w.Placed.Count);

        // after the cooldown, windows already in place are left alone
        c.Now += CabArranger.Cooldown;
        var third = a.ArrangeNow();
        Assert.Equal(0, third.Moved);
        Assert.All(third.Items, i => Assert.Equal("in-place", i.State));
        Assert.Equal(2, w.Placed.Count);
    }

    [Fact]
    public void Minimized_maximized_and_full_screen_windows_are_left_alone()
    {
        var (a, w, _, exes, f) = Arranger();
        for (var i = 0; i < 4; i++) exes.Add(Exe(100 + i, CabLauncher.ExeIn(f[i].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720), minimized: true);
        w.Show(101, 2, new PxRect(0, 0, 1920, 1040), maximized: true);
        w.Show(102, 3, new PxRect(0, 0, 1920, 1080), caption: false);   // covers the monitor: full screen
        // cab 4 has no window yet
        var r = a.ArrangeNow();
        Assert.Empty(w.Placed);
        Assert.Equal(new[] { "skipped", "skipped", "skipped", "skipped" }, r.Items.Select(i => i.State));
        Assert.Contains("Graphics", r.Items[2].Message);
        Assert.Contains("isn't open yet", r.Items[3].Message);
    }

    [Fact]
    public void Borderless_uses_the_whole_tile_for_the_picture()
    {
        var (a, w, _, exes, f) = Arranger();
        var s = a.Settings; s.Borderless = true; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        lock (w.ByPid) w.ByPid[100] = new() { new CabWindow(1, 100, new PxRect(0, 0, 1296, 759), new Insets(8, 31, 8, 8)) };
        a.ArrangeNow();
        var p = Assert.Single(w.Placed);
        Assert.True(p.Borderless);
        Assert.Equal(new PxRect(36, 0, 1848, 1040), p.To);
    }

    [Fact]
    public void Unsupported_platform_moves_nothing_and_says_why()
    {
        var (a, w, _, exes, f) = Arranger();
        w.Unsupported = UnsupportedCabWindows.LinuxMessage;
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        var r = a.ArrangeNow();
        Assert.Equal(UnsupportedCabWindows.LinuxMessage, r.Message);
        Assert.Empty(w.Placed);
        var plan = a.Plan();
        Assert.Equal(UnsupportedCabWindows.LinuxMessage, plan.Unsupported);
        Assert.True(plan.Preview);   // the page still shows a preview from the game folders
        Assert.Equal(4, plan.Tiles.Count);
        Assert.Equal(CabArranger.PreviewArea.W, plan.Bounds.W);
        Assert.Null(new UnsupportedCabWindows().Note);
    }

    [Fact]
    public void Plan_is_read_only_and_names_each_tile()
    {
        var (a, w, _, exes, f) = Arranger();
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(300, CabLauncher.ExeIn(f[2].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        var p = a.Plan();
        Assert.False(p.Preview);
        Assert.Equal(new[] { (1, "Cab 1", "window"), (3, "Cab 3", "no-window") }, p.Tiles.Select(t => (t.Slot, t.Name, t.State)));
        Assert.Empty(w.Placed);
        Assert.Single(p.Monitors);
        Assert.Equal(100, p.Monitors[0].ScalePercent);
    }

    [Fact]
    public async Task Auto_arrange_is_off_by_default()
    {
        var (a, w, _, exes, f) = Arranger();
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        a.CabsStarted();
        await a.Pending;
        Assert.Empty(w.Placed);
    }

    [Fact]
    public async Task Auto_arrange_waits_for_launching_and_settled_windows_then_moves_once()
    {
        var launching = 3;
        var c = new Clock();
        var polls = 0;
        FakeWindows? win = null;
        Task Delay(TimeSpan t, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            c.Now += t;
            if (t == CabArranger.Poll && launching > 0) launching--;
            else if (t == CabArranger.Poll)
            {
                polls++;
                // the game sizes its own window twice while booting, then stops
                if (polls == 1) win!.Show(200, 2, new PxRect(0, 0, 640, 360));
                if (polls == 2) win!.Show(200, 2, new PxRect(0, 0, 1280, 720));
            }
            return Task.CompletedTask;
        }
        var (a, w, _, exes, f) = Arranger(delay: Delay, launching: () => launching > 0, clock: c);
        win = w;
        var s = a.Settings; s.AutoArrange = true; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(200, CabLauncher.ExeIn(f[1].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        a.CabsStarted();
        await a.Pending;
        Assert.Equal(0, launching);
        Assert.Equal(2, w.Placed.Count);                            // exactly one move per window
        Assert.Equal(new nint[] { 1, 2 }, w.Placed.Select(p => p.Handle));
        Assert.Equal("auto", a.Last!.Why);
    }

    [Fact]
    public async Task Auto_arrange_gives_up_waiting_and_arranges_the_windows_it_has()
    {
        var (a, w, c, exes, f) = Arranger();
        var s = a.Settings; s.AutoArrange = true; s.WaitSeconds = 10; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(200, CabLauncher.ExeIn(f[1].Path)));   // never opens a window
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        a.CabsStarted();
        await a.Pending;
        Assert.Single(w.Placed);
        Assert.Equal("auto, after waiting", a.Last!.Why);
    }

    [Fact]
    public async Task Several_starts_close_together_give_one_arrange()
    {
        var gate = new TaskCompletionSource();
        var c = new Clock();
        async Task Delay(TimeSpan t, CancellationToken ct)
        {
            if (t == CabArranger.Debounce) await gate.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            c.Now += t;
        }
        var (a, w, _, exes, f) = Arranger(delay: Delay, clock: c);
        var s = a.Settings; s.AutoArrange = true; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        a.CabsStarted();
        var first = a.Pending;
        a.CabsStarted();
        a.CabsStarted();
        gate.SetResult();
        await first;
        await a.Pending;
        Assert.Single(w.Placed);
    }

    [Fact]
    public async Task Launcher_tells_the_arranger_when_cabs_started()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-arrange-l-" + Guid.NewGuid().ToString("n")[..10]);
        var data = Path.Combine(root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(ParityFixtures.GameFolder(root, "EXVS2IB_V29"), "V29");
        var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), _ => 1, delay: (_, _) => Task.CompletedTask);
        var heard = 0;
        l.Launched += r => { Assert.False(l.Starting); heard += r.Count(x => x.Started); };
        await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.Equal(1, heard);
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    // ---------------- borderless default ----------------

    [Fact]
    public void A_saved_borderless_off_stays_off()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-arrange-s-" + Guid.NewGuid().ToString("n")[..10]);
        Assert.True(CabArrangeSettings.Load(dir).Borderless);                       // new install: on
        new CabArrangeSettings { Borderless = false }.Save(dir);
        Assert.False(CabArrangeSettings.Load(dir).Borderless);                      // an existing saved choice is kept
        File.WriteAllText(Path.Combine(dir, CabArrangeSettings.FileName), "{\"layout\":\"row\",\"borderless\":false}");
        Assert.False(CabArrangeSettings.Load(dir).Borderless);
    }

    [Fact]
    public void Turning_borderless_off_puts_the_frame_back_at_the_next_arrange()
    {
        var (a, w, c, exes, f) = Arranger();
        Assert.True(a.Settings.Borderless);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        a.ArrangeNow();
        Assert.True(Assert.Single(w.Placed).Borderless);
        Assert.Contains((nint)1, w.Frameless);
        var s = a.Settings; s.Borderless = false; a.Save(s);
        Assert.Contains((nint)1, w.Frameless);                                      // saving alone changes no window
        c.Now += CabArranger.Cooldown;
        a.ArrangeNow();
        Assert.Equal(2, w.Placed.Count);                                            // same spot, but the frame comes back
        Assert.False(w.Placed[1].Borderless);
        Assert.DoesNotContain((nint)1, w.Frameless);
        c.Now += CabArranger.Cooldown;
        Assert.Equal(0, a.ArrangeNow().Moved);                                      // then left alone
    }

    // ---------------- spread across monitors ----------------

    private static readonly CabMonitor Left = new(@"\\.\DISPLAY2", 2, new PxRect(-1920, 0, 1920, 1080), new PxRect(-1920, 0, 1920, 1040), 1.0, false);
    private static readonly CabMonitor Main = new(@"\\.\DISPLAY1", 1, new PxRect(0, 0, 2560, 1440), new PxRect(0, 0, 2560, 1392), 1.5, true);
    private static readonly CabMonitor Right = new(@"\\.\DISPLAY3", 3, new PxRect(2560, 0, 1920, 1080), new PxRect(2560, 0, 1920, 1080), 1.0, false);

    [Fact]
    public void Spread_default_order_is_primary_then_left_to_right()
    {
        Assert.Equal(new[] { Main, Left, Right }, CabLayout.DefaultOrder(new[] { Right, Left, Main }));
        var t = CabLayout.Spread(new[] { Right, Left, Main }, 3, null, null, 0, true, Insets.Zero, out var missing);
        Assert.False(missing);
        Assert.Equal(new[] { Main, Left, Right }, t.Select(x => x.Monitor));
        Assert.Equal(new PxRect(43, 0, 2474, 1392), t[0].Rect);           // fills the primary's work area at 16:9 (centred)
        Assert.Equal(new PxRect(-1920 + 36, 0, 1848, 1040), t[1].Rect);
        Assert.Equal(new PxRect(2560, 0, 1920, 1080), t[2].Rect);
        Assert.All(t, x => Assert.True(x.Monitor.Work.Contains(x.Rect)));
    }

    [Fact]
    public void Spread_extra_cabs_share_the_last_or_chosen_monitor_in_a_grid()
    {
        var mons = new[] { Main, Right };
        var last = CabLayout.Spread(mons, 4, null, "last", 0, true, Insets.Zero, out _);
        Assert.Equal(new[] { Main, Right, Right, Right }, last.Select(x => x.Monitor));
        // the three on the right monitor use the Auto 2x2 grid there (third centred on the bottom row)
        Assert.Equal(new[] { new PxRect(2560, 0, 960, 540), new PxRect(3520, 0, 960, 540), new PxRect(3040, 540, 960, 540) }, last.Skip(1).Select(x => x.Rect));
        var chosen = CabLayout.Spread(mons, 3, null, Main.Id, 0, true, Insets.Zero, out var miss);
        Assert.False(miss);
        Assert.Equal(new[] { Main, Right, Main }, chosen.Select(x => x.Monitor));
        Assert.Equal(chosen[0].Rect.W, chosen[2].Rect.W);                   // cabs 1 and 3 side by side on the primary
        Assert.NotEqual(chosen[0].Rect.X, chosen[2].Rect.X);
        CabLayout.Spread(mons, 3, null, @"\\.\DISPLAY9", 0, true, Insets.Zero, out var gone);
        Assert.True(gone);
    }

    [Fact]
    public void Spread_map_puts_each_cab_on_its_monitor_and_scales_the_gap_per_monitor()
    {
        var mons = new[] { Left, Main, Right };
        var t = CabLayout.Spread(mons, 4, new[] { Right.Id, "auto", Right.Id, "" }, null, 8, true, Insets.Zero, out var missing);
        Assert.False(missing);
        Assert.Equal(new[] { Right, Main, Right, Left }, t.Select(x => x.Monitor));
        var (a, b) = (t[0].Rect, t[2].Rect);                                // two cabs share the right monitor, 8 px apart at 100 %
        Assert.Equal(8, b.X - a.Right);
        var dpi = CabLayout.Spread(new[] { Main }, 2, null, null, 8, true, Insets.Zero, out _);
        Assert.Equal(12, dpi[1].Rect.X - dpi[0].Rect.Right);                // 8 px at 150 % = 12
        CabLayout.Spread(mons, 2, new[] { @"\\.\DISPLAY7" }, null, 0, true, Insets.Zero, out var unplugged);
        Assert.True(unplugged);
    }

    [Fact]
    public void Spread_arranges_once_per_window_and_plans_every_monitor()
    {
        var (a, w, c, exes, f) = Arranger();
        w.Mons = new() { Main, Right };
        var s = a.Settings; s.Layout = "spread"; s.Borderless = false; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(200, CabLauncher.ExeIn(f[1].Path)));
        w.Show(100, 1, new PxRect(10, 10, 1280, 720));
        w.Show(200, 2, new PxRect(20, 20, 1280, 720));
        var plan = a.Plan();
        Assert.Equal(new[] { Main.Id, Right.Id }, plan.Screens.Select(x => x.Id));
        Assert.Equal(new PxRect(0, 0, 4480, 1440), plan.Bounds);            // both monitors together for the preview
        Assert.Equal(new[] { Main.Id, Right.Id }, plan.Tiles.Select(t => t.Monitor));
        Assert.Empty(w.Placed);
        a.ArrangeNow();
        Assert.Equal(2, w.Placed.Count);
        Assert.True(Right.Work.Contains(w.Placed[1].To));
        c.Now += CabArranger.Cooldown;
        Assert.Equal(0, a.ArrangeNow().Moved);
        Assert.Equal(2, w.Placed.Count);
    }

    [Fact]
    public void Spread_settings_validate_and_merge()
    {
        var (a, _, _, _, _) = Arranger();
        var m = ClientArrange.Merge(a.Settings, new ClientArrange.SettingsBody { Layout = "spread", SpreadMap = new() { "x", "", "auto", "" }, SpreadFallback = "" });
        a.Save(m);
        Assert.Equal(("spread", "last"), (a.Settings.Layout, a.Settings.SpreadFallback));
        Assert.Equal(new[] { "x" }, a.Settings.SpreadMap);                   // trailing "auto" entries are dropped
        var bad = a.Settings; bad.SpreadMap = new() { "a", "b", "c", "d", "e" };
        Assert.Throws<CabArrangeException>(() => a.Save(bad));
    }

    // ---------------- Client window button ----------------

    [Fact]
    public void Window_button_is_explained_on_linux_and_lists_each_cab()
    {
        var (a, w, _, exes, f) = Arranger();
        Assert.True(a.WindowButton().Enabled);
        w.Unsupported = UnsupportedCabWindows.LinuxMessage;
        Assert.Equal((false, UnsupportedCabWindows.LinuxMessage), a.WindowButton());
        var lines = CabArranger.Lines(new ArrangeReport(DateTimeOffset.Now, "Client window", 1, "Arranged 1 cab window.",
            new[] { new ArrangeItem(1, "Cab 1", "moved", "Moved."), new ArrangeItem(0, "", "skipped", "Only cabs 1–4 are tiled; the others were left where they are.") }));
        Assert.Equal(new[] { "Arranged 1 cab window.", "Cab 1 (Cab 1): Moved.", "Only cabs 1–4 are tiled; the others were left where they are." }, lines);
    }

    [Fact]
    public void Home_uses_the_same_arranger()
    {
        // [2026-12-01] the Client window is gone; Home shows the same Arrange game windows button state and runs the same arranger
        var shell = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "ClientShell.cs"));
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", "home.js"));
        Assert.Contains("rt.Parity.Arrange.WindowButton()", shell);
        Assert.Contains("CabArranger.Lines(last)", shell);
        Assert.Contains("api(\"/api/op/cabs/arrange/now\", {})", js);
        Assert.Contains("a.disabled = !d.arrange.enabled", js);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    // ---------------- [2026-11-30] a frozen cab must not stop the others ----------------

    private static (CabArranger A, FakeWindows W, Clock C, List<string> Log) FourCabs()
    {
        var log = new List<string>();
        var (a, w, c, exes, f) = Arranger(log: log);
        for (var i = 0; i < 4; i++)
        {
            exes.Add(Exe(100 * (i + 1), CabLauncher.ExeIn(f[i].Path)));
            w.Show(100 * (i + 1), i + 1, new PxRect(10 * i, 10 * i, 1280, 720));
        }
        return (a, w, c, log);
    }

    [Fact]
    public void A_not_responding_window_is_left_alone_and_the_others_still_move()
    {
        var (a, w, _, log) = FourCabs();
        w.SetHung(100, 1, true);
        var r = a.ArrangeNow();
        Assert.Equal(new nint[] { 2, 3, 4 }, w.Placed.Select(p => p.Handle));   // cab 1 never touched: no style change, no move
        Assert.Equal(3, r.Moved);
        Assert.Equal("not-responding", r.Items[0].State);
        Assert.Equal(CabArranger.NotRespondingText, r.Items[0].Message);
        Assert.Equal("Arranged 3 of 4 cab windows. See each cab for the others.", r.Message);
        Assert.Contains(log, l => l.Contains("cab 1 not-responding"));
        Assert.Equal("not-responding", a.Plan().Tiles[0].State);
    }

    [Fact]
    public void A_window_that_stops_answering_mid_move_times_out_and_releases_the_lock()
    {
        var (a, w, c, _) = FourCabs();
        a.PlaceWait = TimeSpan.FromMilliseconds(150);
        using var gate = new ManualResetEventSlim(false);
        lock (w.ByPid) w.BlockPlace[1] = gate;
        var sw = Stopwatch.StartNew();
        var r = a.ArrangeNow();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
        Assert.Equal("not-responding", r.Items[0].State);
        Assert.Contains("didn't answer within 1 seconds", r.Items[0].Message);
        Assert.Equal(new[] { "moved", "moved", "moved" }, r.Items.Skip(1).Select(i => i.State));

        // the lock is free: the next press after the cooldown runs, and leaves the still-stuck window alone
        c.Now += CabArranger.Cooldown;
        lock (w.ByPid) { w.Show(200, 2, new PxRect(5, 5, 1280, 720)); }
        var next = a.ArrangeNow();
        Assert.False(next.Refused);
        Assert.Equal("not-responding", next.Items[0].State);
        Assert.Equal("The last arrange is still waiting on this window, so it was left alone.", next.Items[0].Message);
        Assert.Equal("moved", next.Items[1].State);

        // once the window answers, the old call finishes and later presses treat it normally
        gate.Set();
        SpinWait.SpinUntil(() => w.Placed.Any(p => p.Handle == 1), TimeSpan.FromSeconds(5));
        c.Now += CabArranger.Cooldown;
        var after = a.ArrangeNow();
        Assert.Equal("in-place", after.Items[0].State);
    }

    [Fact]
    public async Task A_press_during_an_arrange_says_what_it_waits_on_and_is_logged()
    {
        var (a, w, c, log) = FourCabs();
        a.PlaceWait = TimeSpan.FromSeconds(10);
        using var gate = new ManualResetEventSlim(false);
        lock (w.ByPid) w.BlockPlace[1] = gate;
        var first = Task.Run(() => a.ArrangeNow("manual"));
        Assert.True(SpinWait.SpinUntil(() => w.Waiting, TimeSpan.FromSeconds(5)));
        var busy = a.ArrangeNow("Client window", force: true);
        Assert.True(busy.Refused);
        Assert.Equal("Still arranging the cab windows (waiting on Cab 1). Try again in a moment.", busy.Message);
        Assert.Contains(log, l => l.Contains("(Client window): Still arranging the cab windows (waiting on Cab 1)"));
        Assert.NotSame(busy, a.Last);
        gate.Set();
        var done = await first;
        Assert.Equal(4, done.Moved);

        var cool = a.ArrangeNow();
        Assert.True(cool.Refused);
        Assert.Contains(log, l => l.Contains("just arranged"));
        Assert.Equal(done, a.Last);   // a refused press never replaces the last real report
    }

    [Fact]
    public void A_move_is_checked_and_reported_honestly()
    {
        var (a, w, _, _) = FourCabs();
        w.ReadRects = true;
        lock (w.ByPid) { w.PutBack[2] = new PxRect(10, 10, 1280, 720); w.HangAfterMove.Add(3); }
        var r = a.ArrangeNow();
        Assert.Equal(("moved", "failed", "pending", "moved"), (r.Items[0].State, r.Items[1].State, r.Items[2].State, r.Items[3].State));
        Assert.Equal("The move was accepted, but the window isn't in its tile (it's at 10, 10, 1280×720). The game may have put it back.", r.Items[1].Message);
        Assert.Equal("Sent the move, but the window hasn't applied it yet (not responding). It may move when it answers.", r.Items[2].Message);
        Assert.Equal(2, r.Moved);
        Assert.Equal("Arranged 2 of 4 cab windows. See each cab for the others.", r.Message);
    }

    [Fact]
    public void Nothing_moved_because_every_window_is_frozen()
    {
        var (a, w, _, _) = FourCabs();
        for (var i = 1; i <= 4; i++) w.SetHung(100 * i, i, true);
        var r = a.ArrangeNow();
        Assert.Empty(w.Placed);
        Assert.Equal("No cab window was moved. See each cab below.", r.Message);
    }

    [Fact]
    public async Task Auto_arrange_waits_for_a_frozen_window_then_leaves_it_alone()
    {
        var log = new List<string>();
        var (a, w, c, exes, f) = Arranger(log: log);
        var s = a.Settings; s.AutoArrange = true; s.WaitSeconds = 10; a.Save(s);
        exes.Add(Exe(100, CabLauncher.ExeIn(f[0].Path)));
        exes.Add(Exe(200, CabLauncher.ExeIn(f[1].Path)));
        w.Show(100, 1, new PxRect(0, 0, 1280, 720));
        w.Show(200, 2, new PxRect(5, 5, 1280, 720));
        w.SetHung(100, 1, true);
        var start = c.Now;
        a.CabsStarted();
        await a.Pending;
        Assert.True(c.Now - start >= TimeSpan.FromSeconds(10));   // it waited the whole time for cab 1 to answer
        Assert.Equal(new nint[] { 2 }, w.Placed.Select(p => p.Handle));
        Assert.Equal("auto, after waiting", a.Last!.Why);
        Assert.Equal("not-responding", a.Last.Items[0].State);
    }

    [Fact]
    public void Windows_tiler_checks_for_a_frozen_window_before_changing_it()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer.Local", "Arrange", "WindowsCabWindows.cs"));
        Assert.Contains("IsHungAppWindow", src);
        Assert.Contains("SMTO_ABORTIFHUNG", src);
        var place = src[src.IndexOf("public PlaceOutcome Place(", StringComparison.Ordinal)..];
        Assert.True(place.IndexOf("Responding(w)", StringComparison.Ordinal) < place.IndexOf("SetStyle(", StringComparison.Ordinal));
    }

    // ---------------- page, API and strings ----------------

    static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    [Fact]
    public void Page_has_the_tab_and_uses_only_cssom_styles()
    {
        var html = Asset("cabs.html");
        Assert.Contains("data-tab=\"arrange\"", html);
        Assert.Contains("id=\"arrangecard\"", html);
        Assert.Contains("/arrange.js", html);
        var js = Asset("arrange.js");
        Assert.DoesNotContain("style:", js);          // CSP style-src 'self' blocks style attributes
        Assert.Contains("translate: \"no\"", js);     // cab names are never machine-translated
        Assert.Contains("\"arrange\"", Asset("parity.js"));
    }

    [Fact]
    public void New_strings_are_in_every_language()
    {
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!.Values.ToHashSet();
        var must = new[]
        {
            "Arrange windows", "Arrange cab windows", "Arrange now", "Layout", "Monitor", "Primary monitor", "Gap between windows (px)",
            "Auto (1 full, 2 side by side, 3–4 in a 2×2 grid)", "1×4 (one row)", "4×1 (one column)", "Window found", "No window yet", "Minimized", "Maximized", "Full screen", "Preview",
            "Keep the game picture 16:9 (even margins around the grid)", "Arrange by itself after cabs start", "Hide window frames (borderless)", "Wait for cab windows (seconds)",
            "Display {0} · {1}×{2} · {3}%", "Display {0} (primary) · {1}×{2} · {3}%", "Last arrange:", "Layout preview", "{0} cabs running; only cabs 1–4 are tiled.",
            UnsupportedCabWindows.LinuxMessage, "Already in place.", "Moved.", "Nothing needed moving.", "Arranged 1 cab window.", "Arranged {0} cab windows.",
            "Its window isn't open yet.", "The cab windows were just arranged. Wait a moment before arranging again.", "No cabs from your game folders are running.",
            "Pick a layout: Auto, 1×4 (one row), 4×1 (one column) or Spread across monitors.",
            "Spread across monitors (one cab per screen)", "Display {0}", "Auto (next screen)", "Last screen", "Cab {0} monitor", "Extra cabs go to",
            "A saved monitor isn't connected; its cab takes the next free monitor.", "A saved monitor isn't connected, so its cab took the next free monitor.",
            "Arrange game windows", "Arrange game windows: {0}", "Cab {0} ({1}): {2}", "The gap is 0–64 pixels.", "The wait for cab windows is 10–300 seconds.",
            // [2026-11-30 hung cab]
            "Still arranging the cab windows (waiting on {0}). Try again in a moment.", CabArranger.NotRespondingText,
            "It didn't answer within {0} seconds, so the Client moved on. It may still move when it responds.",
            "The last arrange is still waiting on this window, so it was left alone.",
            "Sent the move, but the window hasn't applied it yet (not responding). It may move when it answers.",
            "The move was accepted, but the window isn't in its tile (it's at {0}, {1}, {2}×{3}). The game may have put it back.",
            "No cab window was moved. See each cab below.", "Arranged {0} of {1} cab windows. See each cab for the others.", "Not responding",
        };
        foreach (var s in must) Assert.True(en.Contains(s), s);
        var keys = new[] { "arrange.busy_on", "arrange.not_responding", "arrange.timed_out", "arrange.still_waiting", "arrange.pending", "arrange.put_back", "arrange.none_moved", "arrange.some_moved", "arrange.state_not_responding" };
        foreach (var lang in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var d = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{lang}.json"))!;
            foreach (var k in keys) Assert.True(d.TryGetValue(k, out var v) && v.Length > 0, $"{lang} {k}");
        }
    }

    [Fact]
    public async Task Api_plan_settings_and_arrange_now()
    {
        await using var c = await TestClient.Start();
        var plan = await c.Get("api/op/cabs/arrange");
        Assert.Equal("auto", plan["settings"]!["layout"]!.GetValue<string>());
        Assert.False(plan["settings"]!["autoArrange"]!.GetValue<bool>());
        var saved = await c.Post("api/op/cabs/arrange/settings", new { layout = "row", gap = 6 });
        Assert.Equal("row", saved["settings"]!["layout"]!.GetValue<string>());
        var bad = await c.PostRaw("api/op/cabs/arrange/settings", new { gap = 99 });
        Assert.Equal(400, (int)bad.StatusCode);
        var now = await c.Post("api/op/cabs/arrange/now", new { });
        Assert.NotNull(now["report"]!["message"]);
        if (OperatingSystem.IsLinux()) Assert.Equal(LinuxArrangeText.NoDesktop, now["report"]!["message"]!.GetValue<string>());   // tests force EXVS2_ARRANGE_BACKEND=none
        Assert.True(File.Exists(Path.Combine(c.Data, CabArrangeSettings.FileName)));
    }
}
