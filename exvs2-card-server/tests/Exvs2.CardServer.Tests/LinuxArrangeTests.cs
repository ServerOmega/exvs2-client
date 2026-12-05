using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.Arrange;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Tests never touch the real desktop: the Linux tiler is forced to "none" for the whole assembly (unless set).</summary>
internal static class NoRealDesktopInTests
{
    [ModuleInitializer]
    internal static void Init()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(LinuxDesktop.ForceVar))) Environment.SetEnvironmentVariable(LinuxDesktop.ForceVar, "none");
    }
}

/// <summary>
/// [2026-11-28 Linux tiler] Desktop detection, the KWin / Hyprland / Sway / X11 readers and commands, gamescope tile sizes
/// and the tile math they use. Every desktop and program here is a fake; nothing is moved.
/// </summary>
public class LinuxArrangeTests
{
    private static Func<string, string?> Env(params (string K, string V)[] kv)
    {
        var d = kv.ToDictionary(x => x.K, x => x.V);
        return k => d.TryGetValue(k, out var v) ? v : null;
    }

    // ---------------- detection ----------------

    [Fact]
    public void Kde_wayland_and_kde_x11_use_kwin()
    {
        Assert.Equal(LinuxBackend.KWin, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "KDE"), ("XDG_SESSION_TYPE", "wayland"), ("WAYLAND_DISPLAY", "wayland-1"), ("DISPLAY", ":0"))).Backend);
        Assert.Equal(LinuxBackend.KWin, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "KDE"), ("XDG_SESSION_TYPE", "x11"), ("DISPLAY", ":0"))).Backend);
        Assert.Equal(LinuxBackend.KWin, LinuxDesktop.Detect(Env(("KDE_SESSION_VERSION", "6"), ("DISPLAY", ":0"))).Backend);
    }

    [Fact]
    public void Hyprland_and_sway_are_found_by_their_sockets_first()
    {
        Assert.Equal(LinuxBackend.Hyprland, LinuxDesktop.Detect(Env(("HYPRLAND_INSTANCE_SIGNATURE", "abc"), ("XDG_CURRENT_DESKTOP", "KDE"), ("XDG_SESSION_TYPE", "wayland"))).Backend);
        Assert.Equal(LinuxBackend.Hyprland, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "Hyprland"), ("XDG_SESSION_TYPE", "wayland"))).Backend);
        Assert.Equal(LinuxBackend.Sway, LinuxDesktop.Detect(Env(("SWAYSOCK", "/run/user/1000/sway-ipc.sock"), ("XDG_SESSION_TYPE", "wayland"))).Backend);
        Assert.Equal(LinuxBackend.Sway, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "sway"), ("XDG_SESSION_TYPE", "wayland"))).Backend);
    }

    [Fact]
    public void Gnome_wayland_is_size_only_and_gnome_x11_uses_x11()
    {
        Assert.Equal(LinuxBackend.GnomeWayland, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "ubuntu:GNOME"), ("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0"))).Backend);
        Assert.Equal(LinuxBackend.X11, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "GNOME"), ("XDG_SESSION_TYPE", "x11"), ("DISPLAY", ":1"))).Backend);
        var w = LinuxDesktop.Create(Env(("XDG_CURRENT_DESKTOP", "GNOME"), ("XDG_SESSION_TYPE", "wayland")), new FakeShell());
        Assert.Equal(LinuxArrangeText.Gnome, w.Unsupported);
        Assert.Empty(w.Monitors());                                                   // no DISPLAY: nothing to read
    }

    [Fact]
    public void Other_desktops_fall_back_to_x11_and_nothing_at_all_says_why()
    {
        Assert.Equal(LinuxBackend.X11, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "XFCE"), ("XDG_SESSION_TYPE", "x11"), ("DISPLAY", ":0"))).Backend);
        Assert.Equal(LinuxBackend.X11, LinuxDesktop.Detect(Env(("XDG_CURRENT_DESKTOP", "COSMIC"), ("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0"))).Backend);
        Assert.Equal(LinuxArrangeText.XWaylandNote, LinuxDesktop.Create(Env(("XDG_CURRENT_DESKTOP", "COSMIC"), ("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0")), new FakeShell()).Note);
        Assert.Equal(LinuxBackend.None, LinuxDesktop.Detect(Env(("XDG_SESSION_TYPE", "tty"))).Backend);
        Assert.Equal(LinuxArrangeText.NoDesktop, LinuxDesktop.Create(Env(), new FakeShell()).Unsupported);
    }

    [Theory]
    [InlineData("kwin", LinuxBackend.KWin)]
    [InlineData("hyprland", LinuxBackend.Hyprland)]
    [InlineData("SWAY", LinuxBackend.Sway)]
    [InlineData("x11", LinuxBackend.X11)]
    [InlineData("none", LinuxBackend.None)]
    public void The_backend_can_be_forced(string v, LinuxBackend want)
    {
        var d = LinuxDesktop.Detect(Env((LinuxDesktop.ForceVar, v), ("XDG_CURRENT_DESKTOP", "KDE"), ("XDG_SESSION_TYPE", "wayland")));
        Assert.Equal(want, d.Backend);
        Assert.True(d.Forced);
    }

    // ---------------- which process owns the window ----------------

    [Fact]
    public void A_gamescope_above_the_cab_owns_its_window_but_the_client_never_does()
    {
        // client 100 -> gamescope 200 -> python 300 -> wine steam.exe 400 -> cab 500
        var tree = new Dictionary<int, (int, string)> { [500] = (400, "vsac29_Release.") , [400] = (300, "steam.exe"), [300] = (200, "python3"), [200] = (100, "gamescope"), [100] = (1, "exvs2-client") };
        var owners = LinuxProcTree.WindowOwners(500, p => tree.TryGetValue(p, out var s) ? s : null, self: 100);
        Assert.Equal(new[] { 500, 200 }, owners);
        var plain = LinuxProcTree.WindowOwners(500, p => p == 500 ? (100, "vsac29") : null, self: 100);
        Assert.Equal(new[] { 500 }, plain);
        Assert.Equal((1234, "my (odd) name"), LinuxProcTree.Parse("42 (my (odd) name) S 1234 42 42 0 -1"));
        Assert.Null(LinuxProcTree.Parse("garbage"));
    }

    // ---------------- KWin ----------------

    private sealed class FakeShell : IArrangeShell
    {
        public readonly List<(string File, string[] Args)> Calls = new();
        public Func<string, string?>? Answer;   // script text -> what the script "prints"
        public bool DbusDown;
        public string? Run(string file, IReadOnlyList<string> args, int timeoutMs = 3000)
        {
            lock (Calls) Calls.Add((file, args.ToArray()));
            if (file == "dbus-send")
            {
                if (DbusDown) return null;
                if (args.Contains("org.kde.kwin.Scripting.loadScript")) { _script = File.ReadAllText(args.First(a => a.StartsWith("string:/", StringComparison.Ordinal))["string:".Length..]); return "method return time=1 sender=:1.2 -> destination=:1.9 serial=7 reply_serial=2\n   int32 3\n"; }
                return "method return time=1\n";
            }
            if (file == "journalctl")
            {
                if (_script is null) return "";
                var nonce = Regex.Match(_script, "EXVS2ARR ([0-9a-f]{16}) ").Groups[1].Value;
                var a = Answer?.Invoke(_script);
                return a is null ? "other line\n" : $"some line\nkwin_wayland[1234]: js: EXVS2ARR {nonce} {a}\nmore\n";
            }
            return Other?.Invoke(file, args.ToArray());
        }
        public Func<string, string[], string?>? Other;
        private string? _script;
        public string? LastScript => _script;
    }

    private const string KwinList = """
{"s":[{"n":"eDP-1","g":[0,0,1536,960],"a":[0,0,1536,914],"d":1.25},{"n":"HDMI-A-1","g":[1536,0,1920,1080],"a":[1536,0,1920,1080],"d":1}],
 "w":[{"i":"{f048c207-e0d4-4d46-af7f-f39742437cc5}","p":200,"f":[10,10,1280,748],"c":[10,38,1280,720],"m":false,"fs":false,"nb":false,"sk":false},
      {"i":"{0be574f1-3161-4c09-8bfe-a285a0d3403a}","p":999,"f":[0,0,1536,914.4],"c":[0,0,1536,914.4],"m":false,"fs":false,"nb":false,"sk":false}]}
""";

    [Fact]
    public void Kwin_reads_screens_and_the_gamescope_window_of_a_cab()
    {
        var sh = new FakeShell { Answer = js => js.Contains("frameGeometry = {") ? "moved" : KwinList.Replace("\n", "") };
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-kwt-" + Guid.NewGuid().ToString("n")[..8]);
        var k = new KWinCabWindows(sh, owners: pid => pid == 500 ? new[] { 500, 200 } : new[] { pid }, scriptDir: dir);
        var mons = k.Monitors();
        Assert.Equal(2, mons.Count);
        Assert.Equal(new CabMonitor("eDP-1", 1, new PxRect(0, 0, 1536, 960), new PxRect(0, 0, 1536, 914), 1.25, true), mons[0]);
        Assert.False(mons[1].Primary);
        var wins = k.WindowsOf(500);
        var w = Assert.Single(wins);
        Assert.Equal(500, w.Pid);                                                       // reported as the cab's window
        Assert.Equal(new PxRect(10, 10, 1280, 748), w.Rect);
        Assert.Equal(new Insets(0, 28, 0, 0), w.Frame);
        Assert.True(w.HasCaption);
        Assert.Empty(k.WindowsOf(777));
        // a move: noBorder + frameGeometry in one script, loaded, run and unloaded
        Assert.Equal(PlaceOutcome.Moved, k.Place(w, new PxRect(0, 0, 768, 432), borderless: true));
        Assert.Contains("w.noBorder = true;", sh.LastScript);
        Assert.Contains("w.frameGeometry = { x: 0, y: 0, width: 768, height: 432 };", sh.LastScript);
        Assert.Contains("{f048c207-e0d4-4d46-af7f-f39742437cc5}", sh.LastScript);
        Assert.True(k.FrameRemovedByUs(w));
        Assert.Contains(sh.Calls, c => c.Args.Contains("/Scripting/Script3") && c.Args.Contains("org.kde.kwin.Script.run"));
        Assert.Contains(sh.Calls, c => c.Args.Contains("org.kde.kwin.Scripting.unloadScript"));
        // turning borderless off puts the frame back on a window we unframed
        Assert.Equal(PlaceOutcome.Moved, k.Place(w with { HasCaption = false }, new PxRect(0, 0, 768, 460), borderless: false));
        Assert.Contains("w.noBorder = false;", sh.LastScript);
        Assert.False(k.FrameRemovedByUs(w));
    }

    [Fact]
    public void Kwin_without_dbus_reads_nothing_and_moves_nothing()
    {
        var sh = new FakeShell { DbusDown = true };
        var k = new KWinCabWindows(sh, scriptDir: Path.Combine(Path.GetTempPath(), "exvs2-kwt-" + Guid.NewGuid().ToString("n")[..8]));
        Assert.Empty(k.Monitors());
        Assert.Empty(k.WindowsOf(5));
        Assert.Equal(PlaceOutcome.Gone, k.Place(new CabWindow(42, 5, new PxRect(0, 0, 100, 100), Insets.Zero), new PxRect(0, 0, 10, 10), true));
    }

    [Fact]
    public void Kwin_script_helpers()
    {
        Assert.Equal(3, KWinCabWindows.ParseInt32Reply("method return\n   int32 3\n"));
        Assert.Equal(-1, KWinCabWindows.ParseInt32Reply("   int32 -1"));
        Assert.Null(KWinCabWindows.ParseInt32Reply(null));
        Assert.Equal("{\"a\":1}", KWinCabWindows.FindAnswer("x\nkwin: js: EXVS2ARR 0011223344556677 {\"a\":1}\n", "0011223344556677"));
        Assert.Null(KWinCabWindows.FindAnswer("EXVS2ARR ffffffffffffffff moved", "0011223344556677"));
        Assert.Throws<ArgumentException>(() => KWinCabWindows.PlaceScript("\"); evil(); (\"", new PxRect(0, 0, 1, 1), -1, "N"));
        var js = KWinCabWindows.PlaceScript("{f048c207-e0d4-4d46-af7f-f39742437cc5}", new PxRect(-1920, 5, 960, 540), -1, "N");
        Assert.DoesNotContain("noBorder", js);
        Assert.Contains("x: -1920, y: 5, width: 960, height: 540", js);
        Assert.Contains("workspace.screens", KWinCabWindows.ListScript("N"));
        Assert.Null(KWinCabWindows.ParseList("not json", DateTimeOffset.Now));
    }

    // ---------------- Hyprland / Sway ----------------

    [Fact]
    public void Hyprland_monitors_clients_and_batch()
    {
        var mons = HyprlandCabWindows.ParseMonitors("""
[{"id":0,"name":"DP-1","width":3840,"height":2160,"x":0,"y":0,"scale":2.0,"transform":0,"reserved":[0,40,0,0],"disabled":false},
 {"id":1,"name":"HDMI-A-1","width":1080,"height":1920,"x":1920,"y":0,"scale":1.0,"transform":1,"reserved":[0,0,0,0]}]
""");
        Assert.Equal(new PxRect(0, 0, 1920, 1080), mons[0].Bounds);
        Assert.Equal(new PxRect(0, 40, 1920, 1040), mons[0].Work);
        Assert.True(mons[0].Primary);
        Assert.Equal(new PxRect(1920, 0, 1920, 1080), mons[1].Bounds);             // rotated: width and height swap
        var cl = HyprlandCabWindows.ParseClients("""
[{"address":"0x55d1c2a0","mapped":true,"hidden":false,"at":[10,20],"size":[1280,720],"floating":false,"fullscreen":0,"pid":200,"title":"gamescope"},
 {"address":"0x55d1c2b0","mapped":true,"hidden":false,"at":[0,0],"size":[1920,1080],"fullscreen":2,"pid":201,"title":"x"}]
""");
        Assert.Equal((nint)0x55d1c2a0, cl[0].Handle);
        Assert.True(cl[0].HasCaption);
        Assert.False(cl[1].HasCaption);
        Assert.Equal("dispatch setfloating address:0x55d1c2a0 ; dispatch setprop address:0x55d1c2a0 noborder 1 ; dispatch resizewindowpixel exact 960 540,address:0x55d1c2a0 ; dispatch movewindowpixel exact 0 40,address:0x55d1c2a0",
            HyprlandCabWindows.Batch((nint)0x55d1c2a0, new PxRect(0, 40, 960, 540), 1));
        var sh = new FakeShell { Other = (f, a) => f == "hyprctl" && a[0] == "-j" && a[1] == "clients" ? "[{\"address\":\"0x10\",\"at\":[0,0],\"size\":[800,450],\"pid\":200}]" : f == "hyprctl" ? "ok" : null };
        var h = new HyprlandCabWindows(sh, pid => new[] { pid, 200 });
        var w = Assert.Single(h.WindowsOf(500));
        Assert.Equal(500, w.Pid);
        Assert.Equal(PlaceOutcome.Moved, h.Place(w, new PxRect(0, 0, 960, 540), true));
        Assert.Contains(sh.Calls, c => c.File == "hyprctl" && c.Args[0] == "--batch");
    }

    [Fact]
    public void Sway_outputs_tree_and_command()
    {
        var mons = SwayCabWindows.ParseOutputs("""
[{"name":"eDP-1","active":true,"rect":{"x":0,"y":0,"width":1536,"height":960},"scale":1.25},{"name":"DP-2","active":false,"rect":{"x":0,"y":0,"width":0,"height":0}}]
""", """[{"name":"1","visible":true,"output":"eDP-1","rect":{"x":0,"y":30,"width":1536,"height":930}}]""");
        var m = Assert.Single(mons);
        Assert.Equal(new PxRect(0, 30, 1536, 930), m.Work);
        var tree = SwayCabWindows.ParseTree("""
{"type":"root","nodes":[{"type":"output","nodes":[{"type":"workspace","name":"1","nodes":[{"type":"con","id":17,"pid":200,"rect":{"x":0,"y":30,"width":1280,"height":720},"deco_rect":{"x":0,"y":0,"width":1280,"height":24},"fullscreen_mode":0}],
 "floating_nodes":[{"type":"floating_con","id":18,"pid":201,"rect":{"x":5,"y":5,"width":640,"height":360},"deco_rect":{"x":0,"y":0,"width":0,"height":0},"fullscreen_mode":1}]}]}]}
""");
        Assert.Equal(2, tree.Count);
        Assert.Equal(new PxRect(0, 6, 1280, 744), tree[0].Rect);
        Assert.Equal(new Insets(0, 24, 0, 0), tree[0].Frame);
        Assert.False(tree[1].HasCaption);
        Assert.Equal("[con_id=17] floating enable, border none, resize set width 960 px height 540 px, move absolute position 0 px 30 px",
            SwayCabWindows.Command(17, new PxRect(0, 30, 960, 540), 1));
    }

    // ---------------- X11 ----------------

    [Fact]
    public void X11_moveresize_request_and_work_area()
    {
        var d = X11CabWindows.MoveResizeData(new PxRect(100, 50, 1280, 748), new Insets(0, 28, 0, 0));
        Assert.Equal(new long[] { 1 | 0xF00 | 0x2000, 100, 50, 1280, 720 }, d);
        Assert.Equal(new PxRect(0, 0, 1920, 1040), X11CabWindows.Clip(new PxRect(0, 0, 1920, 1080), new PxRect(0, 0, 3840, 1040)));
        Assert.Equal(new PxRect(1920, 0, 1920, 1080), X11CabWindows.Clip(new PxRect(1920, 0, 1920, 1080), new PxRect(0, 0, 1920, 1040)));   // work area on another screen
        Assert.Equal(new PxRect(0, 0, 800, 600), X11CabWindows.Clip(new PxRect(0, 0, 800, 600), null));
    }

    // ---------------- gamescope tile size ----------------

    [Fact]
    public void Gamescope_gets_the_tile_size_and_borderless_unless_the_user_set_a_size()
    {
        var o = new GamescopeOptions { Enabled = true };
        var t = LinuxEnv.ForTile(o, 960, 540);
        Assert.Equal((960, 540, "borderless"), (t.OutputWidth!.Value, t.OutputHeight!.Value, t.Window));
        Assert.Null(t.GameWidth);
        Assert.Null(o.OutputWidth);                                                     // the saved options are not changed
        Assert.Same(o, LinuxEnv.ForTile(o, 10, 10));
        var mine = new GamescopeOptions { Enabled = true, OutputWidth = 1280, OutputHeight = 720 };
        Assert.Same(mine, LinuxEnv.ForTile(mine, 960, 540));
        var full = new GamescopeOptions { Enabled = true, Window = "fullscreen" };
        Assert.Same(full, LinuxEnv.ForTile(full, 960, 540));
        var plan = CabLaunch.Compose("/g", "vsac29_Release.exe", new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine" }, new LinuxGlobal { Gamescope = o }, windows: false, which: c => "/usr/bin/" + c, tile: (960, 540));
        Assert.Equal(new[] { "/usr/bin/gamescope", "-W", "960", "-H", "540", "-b", "--", "/usr/bin/wine", "/g/vsac29_Release.exe" }, plan.Psi.ArgumentList.Prepend(plan.Psi.FileName).ToArray());
        var off = CabLaunch.Compose("/g", "vsac29_Release.exe", new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine" }, new LinuxGlobal(), windows: false, which: c => "/usr/bin/" + c, tile: (960, 540));
        Assert.Equal("/usr/bin/wine", off.Psi.FileName);                                // no gamescope: the tile does nothing
    }

    private sealed class Mons : ICabWindowSystem
    {
        public List<CabMonitor> M = new() { new CabMonitor("eDP-1", 1, new PxRect(0, 0, 1536, 960), new PxRect(0, 0, 1536, 914), 1.25, true) };
        public string? Unsupported { get; set; }
        public string? Note => null;
        public IReadOnlyList<CabMonitor> Monitors() => M;
        public IReadOnlyList<CabWindow> WindowsOf(int pid) => Array.Empty<CabWindow>();
        public Insets FrameAfter(CabWindow w, bool borderless) => Insets.Zero;
        public bool FrameRemovedByUs(CabWindow w) => false;
        public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless) => PlaceOutcome.Failed;
    }

    [Fact]
    public void Launch_tile_size_follows_the_cabs_running_or_starting_and_the_layout()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lta-" + Guid.NewGuid().ToString("n")[..8]);
        var names = new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3", "EXVS2IB_V29_P4" };
        var folders = names.Select((d, i) => new GameFolderEntry { Id = "id" + (i + 1), Name = "Cab " + (i + 1), Path = ParityFixtures.GameFolder(root, d) }).ToList();
        var w = new Mons();
        var running = new List<CabRunningCheck.RunningExe>();
        var a = new CabArranger(Path.Combine(root, "data"), () => folders, w, () => running.ToList());
        Assert.True(a.Settings.GamescopeTileSize);                                    // on by default
        // tiles are in logical pixels on a 125 % screen; gamescope -W/-H get device pixels (seen on KDE Plasma 6.8)
        Assert.Equal((1920, 1080), a.LaunchTileSize("id1"));                            // one cab: the whole work area (1536x864), 16:9
        Assert.Equal((960, 540), a.LaunchTileSize("id2", new[] { "id1", "id2" }));      // two side by side (768x432)
        Assert.Equal((960, 540), a.LaunchTileSize("id4", new[] { "id1", "id2", "id3", "id4" }));   // 2x2: 768x457 cells, 16:9
        running.Add(new(41, CabLauncher.ExeIn(folders[0].Path)));
        Assert.Equal((960, 540), a.LaunchTileSize("id3"));                              // cab 1 already runs: 2 cabs
        var s = a.Settings; s.Layout = "row"; a.Save(s);
        Assert.Equal((480, 270), a.LaunchTileSize("id4", new[] { "id2", "id3", "id4" })); // 1x4 on 1536 wide (384x216)
        s.GamescopeTileSize = false; a.Save(s);
        Assert.Null(a.LaunchTileSize("id1"));
        s.GamescopeTileSize = true; a.Save(s);
        w.M.Clear();
        Assert.Null(a.LaunchTileSize("id1"));                                           // no monitor known: gamescope's own size
        Assert.True(CabArrangeSettings.Load(Path.Combine(root, "data")).GamescopeTileSize);
    }

    [Fact]
    public void Tile_for_spread_uses_each_monitor()
    {
        var mons = new List<CabMonitor>
        {
            new("eDP-1", 1, new PxRect(0, 0, 1536, 960), new PxRect(0, 0, 1536, 914), 1.25, true),
            new("HDMI-A-1", 2, new PxRect(1536, 0, 1920, 1080), new PxRect(1536, 0, 1920, 1080), 1.0, false),
        };
        var s = new CabArrangeSettings { Layout = "spread" };
        Assert.Equal(new PxRect(0, 25, 1536, 864), CabArranger.TileFor(s, mons, 2, 0));
        Assert.Equal(new PxRect(1536, 0, 1920, 1080), CabArranger.TileFor(s, mons, 2, 1));
        Assert.Null(CabArranger.TileFor(s, mons, 2, 2));
        Assert.Null(CabArranger.TileFor(s, Array.Empty<CabMonitor>(), 1, 0));
    }

    [Fact]
    public void New_linux_strings_are_in_every_language()
    {
        var must = new[] { LinuxArrangeText.KWinNote, LinuxArrangeText.HyprlandNote, LinuxArrangeText.SwayNote, LinuxArrangeText.XWaylandNote, LinuxArrangeText.Gnome,
            LinuxArrangeText.NoDesktop, LinuxArrangeText.Failed, "Open gamescope cabs at their tile's size" };
        foreach (var loc in new[] { "en", "ja", "zh-Hant", "zh-Hans", "ko" })
        {
            var t = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Exvs2.CardServer.Web.ClientWeb.Asset("i18n." + loc + ".json")!)!;
            var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Exvs2.CardServer.Web.ClientWeb.Asset("i18n.en.json")!)!;
            foreach (var s in must)
            {
                var key = en.First(kv => kv.Value == s).Key;
                Assert.False(string.IsNullOrWhiteSpace(t[key]), loc + " " + key);
                if (loc != "en") Assert.NotEqual(s, t[key]);
            }
        }
    }
}
