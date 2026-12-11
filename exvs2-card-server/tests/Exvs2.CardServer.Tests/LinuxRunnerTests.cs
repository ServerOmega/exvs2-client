using System.Diagnostics;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-28] Linux launch: runner detection (Steam / Proton / Wine / Lutris / Bottles, gamemoderun, gamescope) over fake
/// folder trees, the launch command with its wrappers, global + per-cab environment merging, the Save that used to wipe
/// the variables, and old cab-launch.json files that must keep starting exactly as before.
/// </summary>
public class LinuxRunnerTests
{
    private static string Tmp() => Path.Combine(Path.GetTempPath(), "exvs2-lx-" + Guid.NewGuid().ToString("n")[..10]);
    private static void Touch(string path, string text = "#!/bin/sh\n") { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    private static void Proton(string dir, string? version = null, string? display = null)
    {
        Touch(Path.Combine(dir, "proton"));
        if (version is not null) Touch(Path.Combine(dir, "version"), "1793687165 " + version + "\n");
        if (display is not null) Touch(Path.Combine(dir, "compatibilitytool.vdf"), "\"compatibilitytools\"\n{\n  \"compat_tools\"\n  {\n    \"x\"\n    {\n      \"install_path\" \".\"\n      \"display_name\" \"" + display + "\"\n    }\n  }\n}\n");
    }

    /// <summary>A home folder like the user's laptop: Steam in ~/.local/share/Steam with ~/.steam/steam and ~/.steam/root
    /// linking to it, Proton-GE and Proton-CachyOS in compatibilitytools.d, Valve Protons in steamapps/common, a second
    /// library, Flatpak Steam, a system compat tool, Wine on PATH, Lutris and Bottles runners.</summary>
    private static (string Root, LinuxRunnerScanner Scanner) FakeTree(bool gamescope = false)
    {
        var root = Tmp(); var home = Path.Combine(root, "home");
        var steam = Path.Combine(home, ".local", "share", "Steam");
        Proton(Path.Combine(steam, "steamapps", "common", "Proton 9.0 (Beta)"), "proton-9.0-4");
        Proton(Path.Combine(steam, "steamapps", "common", "Proton Hotfix"), "hotfix-20261110-x86_64");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps", "common", "Proton Broken"));   // no proton script: not a runner
        Directory.CreateDirectory(Path.Combine(steam, "steamapps", "common", "SomeGame"));
        Proton(Path.Combine(steam, "compatibilitytools.d", "Proton-GE Latest"), "GE-Proton11-12", "Proton-GE Latest");
        Proton(Path.Combine(steam, "compatibilitytools.d", "Proton-CachyOS Latest"), "cachyos-11.0-20260703-slr", "Proton-CachyOS Latest");
        var lib2 = Path.Combine(root, "games", "SteamLibrary");
        Proton(Path.Combine(lib2, "steamapps", "common", "Proton - Experimental"), "experimental-11.0");
        Touch(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"" + steam + "\"\n\t\t\"label\"\t\t\"\"\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"" + lib2 + "\"\n\t}\n}\n");
        Directory.CreateDirectory(Path.Combine(home, ".steam"));
        Directory.CreateSymbolicLink(Path.Combine(home, ".steam", "steam"), steam);
        Directory.CreateSymbolicLink(Path.Combine(home, ".steam", "root"), steam + "/");
        var flat = Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");
        Proton(Path.Combine(flat, "steamapps", "common", "Proton 8.0"), "proton-8.0-5");
        var sys = Path.Combine(root, "usr", "share", "steam", "compatibilitytools.d");
        Proton(Path.Combine(sys, "proton-ge-custom"), "GE-Proton10-3");
        var bin = Path.Combine(root, "bin");
        foreach (var b in new[] { "wine", "wine64", "wine-staging", "gamemoderun", "umu-run" }.Concat(gamescope ? new[] { "gamescope" } : Array.Empty<string>())) Touch(Path.Combine(bin, b));
        Touch(Path.Combine(home, ".local", "share", "lutris", "runners", "wine", "lutris-GE-8.26", "bin", "wine"));
        Touch(Path.Combine(home, ".var", "app", "com.usebottles.bottles", "data", "bottles", "runners", "soda-9.0", "bin", "wine"));
        Proton(Path.Combine(home, ".local", "share", "bottles", "runners", "GE-Proton9-20"), "GE-Proton9-20");
        var opt = Path.Combine(root, "opt", "wine-staging");
        Touch(Path.Combine(opt, "bin", "wine"));
        return (root, new LinuxRunnerScanner
        {
            Home = home, DataHome = null, PathDirs = new[] { bin, Path.Combine(root, "nope") }, SystemCompatDirs = new[] { sys },
            OptWineDirs = new[] { opt }, VersionOf = _ => "[gamescope] [Info]  console: gamescope version 3.17.0 (gcc 16.2.1)",
        });
    }

    [Fact]
    public void Detection_finds_steam_proton_builds_wine_lutris_bottles_and_the_wrappers()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, scanner) = FakeTree();
        try
        {
            var scan = scanner.Scan();
            var home = scanner.Home;
            var steam = Path.Combine(home, ".local", "share", "Steam");
            // ~/.steam/steam and ~/.steam/root are links to ~/.local/share/Steam: one Steam folder, each Proton listed once.
            Assert.Equal(2, scan.SteamRoots.Count);
            Assert.Equal(steam, scan.SteamRoots[0]);
            Assert.Equal(scan.Runners.Count, scan.Runners.Select(r => r.Real).Distinct().Count());

            DetectedRunner One(string name) => Assert.Single(scan.Runners, r => r.Name == name);
            var ge = One("Proton-GE Latest");
            Assert.Equal(("proton", "compatibilitytools.d", "GE-Proton11-12", "GE", steam), (ge.Kind, ge.Source, ge.Version, ge.Flavor, ge.SteamRoot));
            Assert.Equal(Path.Combine(steam, "compatibilitytools.d", "Proton-GE Latest"), ge.Path);
            var cachy = One("Proton-CachyOS Latest");
            Assert.Equal(("CachyOS", "cachyos-11.0-20260703-slr"), (cachy.Flavor, cachy.Version));
            Assert.Equal(("Steam", "Valve"), (One("Proton 9.0 (Beta)").Source, One("Proton 9.0 (Beta)").Flavor));
            Assert.Equal("Hotfix", One("Proton Hotfix").Flavor);
            var exp = One("Proton - Experimental");
            Assert.Equal(("Steam library", "Experimental", steam), (exp.Source, exp.Flavor, exp.SteamRoot));
            var flat = One("Proton 8.0");
            Assert.Equal("Steam (Flatpak)", flat.Source);
            Assert.EndsWith(Path.Combine("com.valvesoftware.Steam", ".local", "share", "Steam"), flat.SteamRoot);
            Assert.Equal(("compatibilitytools.d (system)", "GE"), (One("proton-ge-custom").Source, One("proton-ge-custom").Flavor));
            Assert.DoesNotContain(scan.Runners, r => r.Name is "Proton Broken" or "SomeGame");

            Assert.Equal(Path.Combine(root, "bin", "wine"), One("Wine (system)").Path);
            Assert.Equal("wine", One("wine64 (system)").Kind);
            Assert.Equal("wine", One("wine-staging (system)").Kind);
            Assert.Equal(("System", Path.Combine(root, "opt", "wine-staging", "bin", "wine")), (One("wine-staging (wine)").Source, One("wine-staging (wine)").Path));   // WineHQ /opt build
            Assert.Equal(("wine", "Lutris"), (One("lutris-GE-8.26").Kind, One("lutris-GE-8.26").Source));
            Assert.Equal(("wine", "Bottles (Flatpak)"), (One("soda-9.0").Kind, One("soda-9.0").Source));
            Assert.Equal(("proton", "Bottles"), (One("GE-Proton9-20").Kind, One("GE-Proton9-20").Source));
            Assert.Equal("umu", One("umu-run").Kind);
            // Protons first (the dropdown's first group), Steam's own before the system ones.
            Assert.Equal("proton", scan.Runners[0].Kind);

            Assert.True(scan.GameMode.Available);
            Assert.Equal(Path.Combine(root, "bin", "gamemoderun"), scan.GameMode.Path);
            Assert.False(scan.Gamescope.Available);
            Assert.Null(scan.Gamescope.Path);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Detection_reports_gamescope_with_its_version_and_an_empty_home_finds_nothing()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, scanner) = FakeTree(gamescope: true);
        try
        {
            var gs = scanner.Scan().Gamescope;
            Assert.True(gs.Available);
            Assert.Equal("3.17.0", gs.Version);
            var empty = new LinuxRunnerScanner { Home = Path.Combine(root, "empty"), PathDirs = Array.Empty<string>(), SystemCompatDirs = Array.Empty<string>(), OptWineDirs = Array.Empty<string>() }.Scan();
            Assert.Empty(empty.Runners); Assert.Empty(empty.SteamRoots);
            Assert.False(empty.GameMode.Available); Assert.False(empty.Gamescope.Available);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Library_folders_vdf_new_and_old_formats()
    {
        Assert.Equal(new[] { "/a/Steam", "/mnt/games/Steam Library" }, LinuxRunnerScanner.LibraryPaths("\"libraryfolders\"\n{\n \"0\" { \"path\" \"/a/Steam\" \"label\" \"\" }\n \"1\" { \"path\" \"/mnt/games/Steam Library\" }\n}"));
        Assert.Equal(new[] { "/old/lib" }, LinuxRunnerScanner.LibraryPaths("\"LibraryFolders\"\n{\n\t\"TimeNextStatsReport\"\t\t\"1234\"\n\t\"ContentStatsID\"\t\t\"-55\"\n\t\"1\"\t\t\"/old/lib\"\n}"));
        Assert.Equal("GE", LinuxRunnerScanner.Flavor("GE-Proton9-20"));
        Assert.Equal("Valve", LinuxRunnerScanner.Flavor("Proton 9.0 (Beta) proton-9.0-4"));
    }

    // ---------------------------------------------------------------- command line

    private static readonly Func<string, string?> AllInstalled = c => "/usr/bin/" + c;
    private static readonly Func<string, string?> NoneInstalled = _ => null;
    private static LinuxRunner Ge() => new() { Kind = RunnerKind.Proton, RunnerPath = "/s/compatibilitytools.d/Proton-GE Latest", SteamClientPath = "/s" };

    [Fact]
    public void Gamemode_wraps_gamescope_which_wraps_proton_in_that_order()
    {
        var global = new LinuxGlobal
        {
            GameMode = true,
            Gamescope = new GamescopeOptions { Enabled = true, OutputWidth = 1920, OutputHeight = 1080, GameWidth = 1280, GameHeight = 720, Refresh = 60, Window = "fullscreen", Filter = "fsr", Sharpness = 5, ExtraArgs = "--adaptive-sync --cursor '/home/me/my cursor.png'" },
        };
        var plan = CabLaunch.Compose("/g", "vsac29_Release.exe", Ge(), global, windows: false, which: AllInstalled);
        Assert.Empty(plan.Notes);
        Assert.Equal("/usr/bin/gamemoderun", plan.Psi.FileName);
        Assert.Equal(new[] { "/usr/bin/gamescope", "-W", "1920", "-H", "1080", "-w", "1280", "-h", "720", "-r", "60", "-f", "-F", "fsr", "--sharpness", "5", "--adaptive-sync", "--cursor", "/home/me/my cursor.png", "--",
            "/s/compatibilitytools.d/Proton-GE Latest/proton", "run", "/g/vsac29_Release.exe" }, plan.Psi.ArgumentList);
        Assert.Equal("/g", plan.Psi.WorkingDirectory);
        Assert.Equal("/g/.exvs2-prefix", plan.Psi.Environment["STEAM_COMPAT_DATA_PATH"]);
        Assert.Equal("/s", plan.Psi.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"]);
    }

    [Fact]
    public void Wine_and_umu_get_the_same_wrappers_and_borderless_has_its_flag()
    {
        var gs = new GamescopeOptions { Enabled = true, Window = "borderless" };
        var wine = CabLaunch.Compose("/g", "x.exe", new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine", Gamescope = gs }, null, windows: false, which: AllInstalled).Psi;
        Assert.Equal("/usr/bin/gamescope", wine.FileName);
        Assert.Equal(new[] { "-b", "--", "/usr/bin/wine", "/g/x.exe" }, wine.ArgumentList);
        var umu = CabLaunch.Compose("/g", "x.exe", new LinuxRunner { Kind = RunnerKind.Umu, GameMode = true }, null, windows: false, which: AllInstalled).Psi;
        Assert.Equal("/usr/bin/gamemoderun", umu.FileName);
        Assert.Equal(new[] { "umu-run", "/g/x.exe" }, umu.ArgumentList);
    }

    [Fact]
    public void A_wrapper_that_is_not_installed_is_skipped_and_noted()
    {
        var global = new LinuxGlobal { GameMode = true, Gamescope = new GamescopeOptions { Enabled = true } };
        var plan = CabLaunch.Compose("/g", "x.exe", Ge(), global, windows: false, which: NoneInstalled);
        Assert.Equal("/s/compatibilitytools.d/Proton-GE Latest/proton", plan.Psi.FileName);
        Assert.Equal(new[] { "run", "/g/x.exe" }, plan.Psi.ArgumentList);
        Assert.Equal(new[] { CabLaunch.GamescopeMissing, CabLaunch.GameModeMissing }, plan.Notes);
    }

    [Fact]
    public void A_cab_setting_beats_the_global_one_and_null_follows_it()
    {
        var global = new LinuxGlobal { GameMode = true, Gamescope = new GamescopeOptions { Enabled = true, Refresh = 144 } };
        var off = Ge(); off.GameMode = false; off.Gamescope = new GamescopeOptions { Enabled = false };
        var p = CabLaunch.Compose("/g", "x.exe", off, global, windows: false, which: AllInstalled).Psi;
        Assert.EndsWith("/proton", p.FileName);
        var follow = CabLaunch.Compose("/g", "x.exe", Ge(), global, windows: false, which: AllInstalled).Psi;
        Assert.Equal("/usr/bin/gamemoderun", follow.FileName);
        Assert.Equal(new[] { "/usr/bin/gamescope", "-r", "144", "--" }, follow.ArgumentList.Take(4));
        var own = Ge(); own.Gamescope = new GamescopeOptions { Enabled = true, GameWidth = 960, GameHeight = 540, Filter = "nis" };
        var o = CabLaunch.Compose("/g", "x.exe", own, global, windows: false, which: AllInstalled).Psi;
        Assert.Equal(new[] { "/usr/bin/gamescope", "-w", "960", "-h", "540", "-F", "nis", "--" }, o.ArgumentList.Take(8));
        Assert.False(LinuxEnv.EffectiveGameMode(null, Ge()));
        // Windows never wraps anything.
        var win = CabLaunch.Compose("C:/g", "x.exe", own, global, windows: true, which: AllInstalled).Psi;
        Assert.Equal(Path.Combine("C:/g", "x.exe"), win.FileName);
        Assert.Empty(win.ArgumentList);
    }

    [Fact]
    public void Extra_gamescope_options_split_like_a_shell_and_bad_ones_are_refused()
    {
        Assert.Equal(new[] { "--a", "b c", "d\"e", "", "f'g" }, LinuxEnv.SplitArgs("--a 'b c' \"d\\\"e\" '' f\\'g"));
        Assert.Empty(LinuxEnv.SplitArgs("   "));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { ExtraArgs = "--a 'open" }));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { ExtraArgs = "--rt -- wine" }));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { Filter = "bicubic" }));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { Window = "maximized" }));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { OutputWidth = 99999 }));
        Assert.NotNull(LinuxEnv.CheckGamescope(new GamescopeOptions { Sharpness = 21 }));
        Assert.Null(LinuxEnv.CheckGamescope(new GamescopeOptions { Enabled = true, OutputWidth = 2560, Refresh = 165, Filter = "FSR", Window = "Fullscreen", ExtraArgs = "--hdr-enabled" }));
        Assert.Equal("/usr/bin/gamescope -F fsr -- '/s/Proton GE/proton' run /g/x.exe", LinuxEnv.Quote(new[] { "/usr/bin/gamescope", "-F", "fsr", "--", "/s/Proton GE/proton", "run", "/g/x.exe" }));
    }

    // ---------------------------------------------------------------- environment

    [Fact]
    public void Global_then_cab_variables_with_dll_overrides_and_preload_merged()
    {
        var global = new LinuxGlobal { Env = { ["DXVK_HUD"] = "fps", ["PROTON_LOG"] = "1", ["WINEDLLOVERRIDES"] = "dinput8=n,b;dxgi=b", ["LD_PRELOAD"] = "/g.so" } };
        var cab = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", Env = { ["DXVK_HUD"] = "0", ["WINEDLLOVERRIDES"] = "d3d12=n,b;d3d12core=n,b;dxgi=n,b", ["LD_PRELOAD"] = "/c.so" }, ExtraDllOverrides = "d3d11=n,b; winmm,version=n,b" };
        var env = LinuxEnv.Effective(global, cab);
        Assert.Equal("0", env["DXVK_HUD"]);          // the cab wins
        Assert.Equal("1", env["PROTON_LOG"]);        // the global one stays
        Assert.Equal("dinput8=n,b;dxgi=n,b;d3d12=n,b;d3d12core=n,b;d3d11=n,b;winmm=n,b;version=n,b;xinput9_1_0=n,b", env["WINEDLLOVERRIDES"]);
        Assert.Equal("/c.so:/g.so", env["LD_PRELOAD"]);
        var psi = CabLaunch.Compose("/g", "x.exe", cab, global, windows: false, reuseShim: "/pack/libexvs2reuse.so", which: NoneInstalled).Psi;
        Assert.Equal("/pack/libexvs2reuse.so:/c.so:/g.so", psi.Environment["LD_PRELOAD"]);
        Assert.Equal(env["WINEDLLOVERRIDES"], psi.Environment["WINEDLLOVERRIDES"]);
    }

    [Fact]
    public void The_hook_override_is_always_kept()
    {
        Assert.Equal("xinput9_1_0=n,b", LinuxEnv.Effective(null, new LinuxRunner())["WINEDLLOVERRIDES"]);
        // even a cab or global value that names it differently can't drop the hook
        var env = LinuxEnv.Effective(new LinuxGlobal { Env = { ["WINEDLLOVERRIDES"] = "XINPUT9_1_0=b" } }, new LinuxRunner { ExtraDllOverrides = "xinput9_1_0=" });
        Assert.Equal("XINPUT9_1_0=n,b", env["WINEDLLOVERRIDES"]);
        Assert.Equal("a=n,b;b=n,b;c=", LinuxEnv.MergeDllOverrides("a,b=n,b;c"));
        Assert.Equal("", LinuxEnv.MergeDllOverrides(null, "", " ; "));
    }

    // ---------------------------------------------------------------- migration and Save

    /// <summary>The user's real cab-launch.json shape (paths changed to fake ones).</summary>
    private const string OldProfileJson = """
[
  {
    "name": "V29",
    "linux": {
      "kind": "proton",
      "runnerPath": "/home/me/.steam/steam/compatibilitytools.d/Proton-GE Latest",
      "prefixPath": null,
      "steamClientPath": "/home/me/.steam/steam",
      "env": {
        "LD_PRELOAD": "/home/me/.local/share/exvs2-proton/libexvs2reuse.so",
        "WINEDLLOVERRIDES": "d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b"
      }
    }
  }
]
""";

    private static (string Root, string Data, string Folder, CabLauncher L, List<ProcessStartInfo> Started) OldSetup(Func<string, string?>? which = null)
    {
        var root = Tmp(); var data = Path.Combine(root, "data");
        var games = new GameFolderService(data);
        var folder = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
        games.Add(folder, "V29");
        File.WriteAllText(Path.Combine(data, "cab-launch.json"), OldProfileJson);
        var started = new List<ProcessStartInfo>();
        var l = new CabLauncher(data, games, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { started.Add(psi); return 1; }, delay: (_, _) => Task.CompletedTask,
            hooks: ParityFixtures.BundledHook(data, root, folder), reuseShim: () => "/pack/native/libexvs2reuse.so", which: which ?? AllInstalled);
        return (root, data, folder, l, started);
    }

    [Fact]
    public async Task An_existing_cab_launch_json_starts_exactly_as_before()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, data, folder, l, started) = OldSetup();
        try
        {
            var r = await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.True(r.Single().Started, r.Single().Message);
            if (DevOverrides.HonoredInThisBuild) Assert.StartsWith(CabLauncher.LocalPlayOnly, r.Single().Message);   // the fixture exe is a local test exe: local play only (integrity gate)
            else Assert.StartsWith(GameExeTrust.WarnOfflineModified, r.Single().Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            var psi = started.Single();
            // no linux-launch.json yet: no wrappers, the same command and variables as the build before this one
            Assert.False(File.Exists(Path.Combine(data, "linux-launch.json")));
            Assert.Equal("/home/me/.steam/steam/compatibilitytools.d/Proton-GE Latest/proton", psi.FileName);
            Assert.Equal(new[] { "run", Path.Combine(folder, "vsac29_Release.exe") }, psi.ArgumentList);
            Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", psi.Environment["WINEDLLOVERRIDES"]);
            Assert.Equal("/pack/native/libexvs2reuse.so:/home/me/.local/share/exvs2-proton/libexvs2reuse.so", psi.Environment["LD_PRELOAD"]);
            Assert.Equal(Path.Combine(folder, ".exvs2-prefix"), psi.Environment["STEAM_COMPAT_DATA_PATH"]);
            Assert.Equal("/home/me/.steam/steam", psi.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"]);
            var old = CabLaunch.Build(folder, "vsac29_Release.exe", l.Profiles().Single().Linux, windows: false, reuseShim: "/pack/native/libexvs2reuse.so");
            Assert.Equal(old.FileName, psi.FileName);
            Assert.Equal(old.ArgumentList, psi.ArgumentList);
            Assert.Equal(old.Environment["WINEDLLOVERRIDES"], psi.Environment["WINEDLLOVERRIDES"]);
            // the new fields read back as "follow the global setting"
            var prof = l.Profiles().Single().Linux!;
            Assert.Null(prof.GameMode); Assert.Null(prof.Gamescope); Assert.Null(prof.ExtraDllOverrides); Assert.True(prof.ReuseShim);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Global_gamemode_and_gamescope_wrap_an_existing_cab_and_a_missing_one_is_reported()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, _, _, l, started) = OldSetup(which: c => c == "gamemoderun" ? "/usr/bin/gamemoderun" : null);
        try
        {
            l.SaveGlobal(new LinuxGlobal { GameMode = true, Gamescope = new GamescopeOptions { Enabled = true, Window = "fullscreen" }, Env = { ["DXVK_ASYNC"] = "1" } });
            var r = (await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero)).Single();
            Assert.True(r.Started);
            if (DevOverrides.HonoredInThisBuild) Assert.StartsWith(CabLauncher.LocalPlayOnly, r.Message);   // the fixture exe is a local test exe: local play only (integrity gate)
            else Assert.StartsWith(GameExeTrust.WarnOfflineModified, r.Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            Assert.EndsWith(" " + CabLaunch.GamescopeMissing, r.Message);
            var psi = started.Single();
            Assert.Equal("/usr/bin/gamemoderun", psi.FileName);
            Assert.Equal("/home/me/.steam/steam/compatibilitytools.d/Proton-GE Latest/proton", psi.ArgumentList[0]);
            Assert.Equal("1", psi.Environment["DXVK_ASYNC"]);
            Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", psi.Environment["WINEDLLOVERRIDES"]);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void A_save_without_the_variables_keeps_them_and_the_editor_save_replaces_them()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, _, _, l, _) = OldSetup();
        try
        {
            // what the old page posted: env {} -> the AMD fix and the shim preload must survive
            l.SaveFromPage(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/new/Proton-CachyOS Latest", SteamClientPath = "/home/me/.steam/steam" } }, envEdited: false);
            var p = l.Profiles().Single().Linux!;
            Assert.Equal("/new/Proton-CachyOS Latest", p.RunnerPath);
            Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", p.Env["WINEDLLOVERRIDES"]);
            Assert.Equal("/home/me/.local/share/exvs2-proton/libexvs2reuse.so", p.Env["LD_PRELOAD"]);
            // a posted WINEDLLOVERRIDES merges per DLL instead of replacing
            l.SaveFromPage(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", Env = { ["WINEDLLOVERRIDES"] = "d3d11=n,b", ["DXVK_HUD"] = "fps" } } }, envEdited: false);
            p = l.Profiles().Single().Linux!;
            Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b;d3d11=n,b", p.Env["WINEDLLOVERRIDES"]);
            Assert.Equal("fps", p.Env["DXVK_HUD"]);
            // the new page's editor shows every variable and sends the full list back: that list is the whole list
            l.SaveFromPage(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", Env = { ["WINEDLLOVERRIDES"] = "dxgi=n,b" }, GameMode = false, ExtraDllOverrides = "  " } }, envEdited: true);
            p = l.Profiles().Single().Linux!;
            Assert.Equal(new Dictionary<string, string> { ["WINEDLLOVERRIDES"] = "dxgi=n,b" }, p.Env);
            Assert.False(p.GameMode); Assert.Null(p.ExtraDllOverrides);
            // ...and the hook still loads
            Assert.Equal("dxgi=n,b;xinput9_1_0=n,b", LinuxEnv.Effective(null, p)["WINEDLLOVERRIDES"]);
            Assert.Throws<GameFolderException>(() => l.SaveFromPage(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", ExtraDllOverrides = "d3d11=n,b\nrm -rf" } }, true));
            Assert.Throws<GameFolderException>(() => l.SaveFromPage(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", Gamescope = new GamescopeOptions { Filter = "x" } } }, true));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Global_settings_round_trip_and_are_checked()
    {
        var root = Tmp(); var data = Path.Combine(root, "data");
        try
        {
            var l = new CabLauncher(data, new GameFolderService(data), start: _ => 1);
            Assert.Empty(l.Global().Env); Assert.False(l.Global().GameMode); Assert.False(l.Global().Gamescope.Enabled);
            l.SaveGlobal(new LinuxGlobal { Env = { ["PROTON_ENABLE_WAYLAND"] = "1" }, GameMode = true, Gamescope = new GamescopeOptions { Enabled = true, OutputWidth = 2560, OutputHeight = 1440, Filter = "fsr" } });
            var g = l.Global();
            Assert.Equal("1", g.Env["PROTON_ENABLE_WAYLAND"]); Assert.True(g.GameMode);
            Assert.Equal((true, 2560, 1440, "fsr"), (g.Gamescope.Enabled, g.Gamescope.OutputWidth, g.Gamescope.OutputHeight, g.Gamescope.Filter));
            Assert.Throws<GameFolderException>(() => l.SaveGlobal(new LinuxGlobal { Env = { ["1BAD"] = "x" } }));
            Assert.Throws<GameFolderException>(() => l.SaveGlobal(new LinuxGlobal { Env = { ["OK"] = "a\nb" } }));
            Assert.Throws<GameFolderException>(() => l.SaveGlobal(new LinuxGlobal { Gamescope = new GamescopeOptions { ExtraArgs = "--" } }));
            File.WriteAllText(Path.Combine(data, "linux-launch.json"), "{ nope");
            Assert.Throws<GameFolderException>(() => l.Global());
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------------------------------------------------------------- web routes

    [Fact]
    public async Task Routes_list_runners_save_global_settings_and_preview_the_command()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var c = await TestClient.Start();
        var scan = new RunnerScan(new[] { new DetectedRunner("proton", "Proton-GE Latest", "/s/compatibilitytools.d/Proton-GE Latest", "compatibilitytools.d", "GE-Proton11-12", "/s", "GE", "/s/compatibilitytools.d/Proton-GE Latest") },
            new[] { "/s" }, new DetectedTool("gamemoderun", true, "/usr/bin/gamemoderun"), new DetectedTool("gamescope", false, null), DateTimeOffset.Now);
        var scans = 0;
        c.Rt.Parity.Runners = new LinuxRunnerCache(() => { scans++; return scan; });
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()), _ => 1, (_, _) => Task.CompletedTask, reuseShim: () => null, which: cmd => cmd == "gamemoderun" ? "/usr/bin/gamemoderun" : null);
        var r = await c.Get("api/op/linux/runners");
        Assert.Equal("Proton-GE Latest", r["runners"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("/s", r["runners"]![0]!["steamRoot"]!.GetValue<string>());
        Assert.True(r["gameMode"]!["available"]!.GetValue<bool>());
        Assert.False(r["gamescope"]!["available"]!.GetValue<bool>());
        await c.Get("api/op/linux/runners");
        Assert.Equal(1, scans);                     // cached
        await c.Get("api/op/linux/runners?refresh=true");
        Assert.Equal(2, scans);                     // Refresh rescans

        await c.Post("api/op/linux/global", new { env = new Dictionary<string, string> { ["DXVK_HUD"] = "fps" }, gameMode = true, gamescope = new { enabled = false } });
        var g = await c.Get("api/op/linux/global");
        Assert.True(g["gameMode"]!.GetValue<bool>());
        Assert.Equal("fps", g["env"]!["DXVK_HUD"]!.GetValue<string>());
        var bad = await c.PostRaw("api/op/linux/global", new { gamescope = new { enabled = true, filter = "bogus" } });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);

        var folder = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        File.WriteAllText(Path.Combine(c.Data, "cab-launch.json"), OldProfileJson);
        // an old page's Save (env: {}) keeps the AMD fix overrides
        await c.Post("api/op/cabs/profile", new { name = "V29", linux = new { kind = "proton", runnerPath = "/s/compatibilitytools.d/Proton-GE Latest", steamClientPath = "/s", env = new { } } });
        var prof = await c.Get("api/op/cabs/profile?name=V29");
        Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", prof["linux"]!["env"]!["WINEDLLOVERRIDES"]!.GetValue<string>());
        Assert.Equal("/s/compatibilitytools.d/Proton-GE Latest", prof["runnerReal"]!.GetValue<string>());
        var pv = await c.Post("api/op/cabs/launch-preview", new { name = "V29", linux = new { kind = "proton", runnerPath = "/s/P", steamClientPath = "/s", env = new { }, gamescope = new { enabled = true, refresh = 60 } } });
        Assert.StartsWith("/usr/bin/gamemoderun /s/P/proton run ", pv["command"]!.GetValue<string>());
        Assert.Contains(pv["env"]!.AsArray(), e => e!["name"]!.GetValue<string>() == "DXVK_HUD" && e["value"]!.GetValue<string>() == "fps");
        Assert.Equal(CabLaunch.GamescopeMissing, pv["notes"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Every_new_string_has_all_five_languages()
    {
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        foreach (var s in new[] { CabLaunch.GameModeMissing, CabLaunch.GamescopeMissing, "Linux launch", "Extra DLL overrides", "Runners found on this PC", "Launch command preview" })
            Assert.Contains(s, en.Values);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            foreach (var k in en.Keys.Where(k => k.StartsWith("extra.lx_"))) Assert.True(t.ContainsKey(k) && t[k].Length > 0, loc + " " + k);
        }
    }
    // ---------------------------------------------------------------- broken copied prefix

    private static void BrokenPfx(string prefix, bool proton, bool steam = false, bool kernel = false)
    {
        var wine = proton ? Path.Combine(prefix, "pfx") : prefix;
        var sys = Path.Combine(wine, "drive_c", "windows", "system32");
        Directory.CreateDirectory(sys);
        if (kernel) File.WriteAllText(Path.Combine(sys, "kernel32.dll"), "k");
        if (steam) File.WriteAllText(Path.Combine(sys, "steam.exe"), "s");
    }

    [Fact]
    public void A_copied_prefix_missing_steam_exe_or_kernel32_is_renamed_not_deleted_and_a_fresh_folder_is_made()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Tmp();
        try
        {
            var now = new DateTime(2026, 11, 28, 10, 5, 0);
            var protonDir = Path.Combine(root, "p1", ".exvs2-prefix");
            BrokenPfx(protonDir, proton: true, steam: false, kernel: false);
            File.WriteAllText(Path.Combine(protonDir, "keep-me"), "copied");
            Assert.True(CabLaunch.IsBrokenCopiedPrefix(protonDir, RunnerKind.Proton));
            var prep = CabLaunch.PreparePrefix(Path.Combine(root, "p1"), new LinuxRunner { Kind = RunnerKind.Proton }, windows: false, now: () => now);
            var moved = protonDir + ".broken-20261128-100500";
            Assert.Equal(protonDir, prep.Folder);
            Assert.Equal(string.Format(CabLaunch.BrokenPrefixNote, moved), prep.Note);
            Assert.True(Directory.Exists(moved));
            Assert.Equal("copied", File.ReadAllText(Path.Combine(moved, "keep-me")));
            Assert.True(Directory.Exists(protonDir));
            Assert.False(Directory.Exists(Path.Combine(protonDir, "pfx")));   // fresh empty folder
            Assert.False(CabLaunch.IsBrokenCopiedPrefix(protonDir, RunnerKind.Proton));

            // already-renamed dest: a second broken prefix gets a -2 suffix, never overwrites
            var p2 = Path.Combine(root, "p2");
            var dir2 = Path.Combine(p2, ".exvs2-prefix");
            BrokenPfx(dir2, proton: true, steam: false, kernel: true);   // kernel only: still broken for Proton (no steam.exe)
            Directory.CreateDirectory(dir2 + ".broken-20261128-100500");
            var prep2 = CabLaunch.PreparePrefix(p2, new LinuxRunner { Kind = RunnerKind.Proton }, windows: false, now: () => now);
            Assert.True(Directory.Exists(dir2 + ".broken-20261128-100500-2"));
            Assert.Contains("-2", prep2.Note);

            // Wine: drive_c without kernel32.dll
            var wineDir = Path.Combine(root, "w1", ".exvs2-prefix");
            BrokenPfx(wineDir, proton: false);
            Assert.True(CabLaunch.IsBrokenCopiedPrefix(wineDir, RunnerKind.Wine));
            var w = CabLaunch.PreparePrefix(Path.Combine(root, "w1"), new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "wine" }, windows: false, now: () => now);
            Assert.True(Directory.Exists(wineDir + ".broken-20261128-100500"));
            Assert.NotNull(w.Note);

            // healthy Proton prefix (steam.exe + kernel32) and a fresh empty one are left alone
            var ok = Path.Combine(root, "ok", ".exvs2-prefix");
            BrokenPfx(ok, proton: true, steam: true, kernel: true);
            File.WriteAllText(Path.Combine(ok, "keep"), "ok");
            var h = CabLaunch.PreparePrefix(Path.Combine(root, "ok"), new LinuxRunner { Kind = RunnerKind.Proton }, windows: false, now: () => now);
            Assert.Null(h.Note);
            Assert.Equal("ok", File.ReadAllText(Path.Combine(ok, "keep")));
            var fresh = Path.Combine(root, "fresh");
            var f = CabLaunch.PreparePrefix(fresh, new LinuxRunner { Kind = RunnerKind.Proton }, windows: false);
            Assert.Null(f.Note);
            Assert.True(Directory.Exists(Path.Combine(fresh, ".exvs2-prefix")));
            Assert.False(CabLaunch.IsBrokenCopiedPrefix(Path.Combine(fresh, ".exvs2-prefix"), RunnerKind.Proton));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Start_moves_a_broken_prefix_aside_and_mentions_it_in_the_receipt()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Tmp(); var data = Path.Combine(root, "data");
        try
        {
            var games = new GameFolderService(data);
            var folder = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
            games.Add(folder, "V29");
            BrokenPfx(Path.Combine(folder, ".exvs2-prefix"), proton: true);
            var l = new CabLauncher(data, games, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: _ => 1, delay: (_, _) => Task.CompletedTask,
                hooks: ParityFixtures.BundledHook(data, root, folder), reuseShim: () => "/pack/libexvs2reuse.so", which: _ => null);
            l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/p", SteamClientPath = "/s" } });
            var r = (await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero)).Single();
            Assert.True(r.Started, r.Message);
            Assert.Contains(".exvs2-prefix.broken-", r.Message);
            if (DevOverrides.HonoredInThisBuild) Assert.Contains(CabLauncher.LocalPlayOnly, r.Message);   // the fixture exe is a local test exe: local play only (integrity gate)
            else Assert.Contains(GameExeTrust.WarnOfflineModified, r.Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            Assert.True(Directory.Exists(Directory.GetDirectories(folder, ".exvs2-prefix.broken-*").Single()));
            Assert.True(Directory.Exists(Path.Combine(folder, ".exvs2-prefix")));
            Assert.False(Directory.Exists(Path.Combine(folder, ".exvs2-prefix", "pfx", "drive_c")));   // drive mappings may create pfx/dosdevices, but not a fake drive_c
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void CloneRunner_copies_the_main_cabs_env_including_amd_overrides_and_the_maker_still_skips_the_prefix()
    {
        var from = new LinuxRunner
        {
            Kind = RunnerKind.Proton, RunnerPath = "/s/Proton-GE Latest", SteamClientPath = "/s", PrefixPath = "/shared/prefix",
            Env = { ["WINEDLLOVERRIDES"] = "d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", ["LD_PRELOAD"] = "/shim.so" },
            ExtraDllOverrides = "d3d11=n,b", GameMode = true,
        };
        var copy = CabLauncher.CloneRunner(from);
        Assert.Equal(from.Env["WINEDLLOVERRIDES"], copy.Env["WINEDLLOVERRIDES"]);
        Assert.Equal("/shim.so", copy.Env["LD_PRELOAD"]);
        Assert.Equal("d3d11=n,b", copy.ExtraDllOverrides);
        Assert.True(copy.GameMode);
        Assert.Null(copy.PrefixPath);   // each cab keeps its own prefix
        Assert.NotSame(from.Env, copy.Env);
        copy.Env["WINEDLLOVERRIDES"] = "changed";
        Assert.Equal("d3d12=n,b;d3d12core=n,b;dxgi=n,b;xinput9_1_0=n,b", from.Env["WINEDLLOVERRIDES"]);
        Assert.Contains(".exvs2-prefix", LinkedCabFolders.SkipDirs);
    }

    [Fact]
    public void Every_new_prefix_string_has_all_five_languages()
    {
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Contains(CabLaunch.BrokenPrefixNote, en.Values);
        Assert.Contains(CabLaunch.BrokenPrefixMove, en.Values);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.True(t.ContainsKey("extra.lx_broken_prefix") && t["extra.lx_broken_prefix"].Length > 0, loc);
        }
    }

}
