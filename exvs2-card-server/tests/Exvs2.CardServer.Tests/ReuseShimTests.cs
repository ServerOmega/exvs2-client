using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] The SO_REUSEADDR shim every Linux cab launch preloads (cab + LM on one PC need it, else 21-01).</summary>
public class ReuseShimTests
{
    private static string Tmp() => Path.Combine(Path.GetTempPath(), "exvs2-shim-" + Guid.NewGuid().ToString("n")[..10]);

    [Fact]
    public void Linux_proton_wine_and_umu_launches_preload_the_shim_by_default()
    {
        foreach (var kind in new[] { RunnerKind.Proton, RunnerKind.Wine, RunnerKind.Umu })
        {
            var psi = CabLaunch.Build("/g", "vsac29_Release.exe", new LinuxRunner { Kind = kind, RunnerPath = "/r" }, windows: false, reuseShim: "/pack/native/libexvs2reuse.so");
            Assert.Equal("/pack/native/libexvs2reuse.so", psi.Environment["LD_PRELOAD"]);
        }
    }

    [Fact]
    public void The_shim_merges_in_front_of_the_users_own_preload_without_duplicates()
    {
        var l = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = "/r", Env = { ["LD_PRELOAD"] = "/u/mine.so:/pack/native/libexvs2reuse.so" } };
        var psi = CabLaunch.Build("/g", "x.exe", l, windows: false, reuseShim: "/pack/native/libexvs2reuse.so");
        Assert.Equal("/pack/native/libexvs2reuse.so:/u/mine.so", psi.Environment["LD_PRELOAD"]);
        Assert.Equal("/s.so:/a.so:/b.so", ReuseShim.Merge("/s.so", "/a.so /b.so", "/a.so", null));
        Assert.Equal("/s.so", ReuseShim.Merge("/s.so"));
    }

    [Fact]
    public void It_can_be_turned_off_and_windows_never_gets_it()
    {
        var off = CabLaunch.Build("/g", "x.exe", new LinuxRunner { Kind = RunnerKind.Wine, ReuseShim = false, Env = { ["LD_PRELOAD"] = "/u.so" } }, windows: false, reuseShim: "/s.so");
        Assert.Equal("/u.so", off.Environment["LD_PRELOAD"]);
        Assert.DoesNotContain("/s.so", off.Environment["LD_PRELOAD"]);
        var win = CabLaunch.Build("C:/g", "x.exe", null, windows: true, reuseShim: "/s.so");
        Assert.False(win.Environment.TryGetValue("LD_PRELOAD", out var v) && v!.Contains("/s.so"));
        Assert.Null(ReuseShimLocateOnWindowsIsNull());
        Assert.True(new LinuxRunner().ReuseShim); // on by default
    }

    private static string? ReuseShimLocateOnWindowsIsNull() => OperatingSystem.IsWindows() ? ReuseShim.Locate(new[] { "/x" }, "/y") : null;

    [Fact]
    public void Locate_prefers_the_pack_then_the_data_folder_then_builds_once_from_the_embedded_source()
    {
        if (OperatingSystem.IsWindows()) return;
        ReuseShim.ResetBuildAttempt();
        var pack = Tmp(); var data = Tmp();
        Directory.CreateDirectory(Path.Combine(pack, "native")); Directory.CreateDirectory(data);
        try
        {
            // nothing anywhere and building not allowed
            Assert.Null(ReuseShim.Locate(new[] { pack }, data, allowBuild: false));
            // build from the embedded source with a fake compiler (it receives the .c file and writes the .so)
            string? seenSrc = null;
            var p = ReuseShim.Locate(new[] { pack }, data, (src, outp) => { seenSrc = File.ReadAllText(src); File.WriteAllText(outp, "so"); return true; });
            Assert.Equal(Path.Combine(data, "native", "libexvs2reuse.so"), p);
            Assert.Contains("SO_BINDTODEVICE", seenSrc);
            Assert.Contains("SO_REUSEADDR", seenSrc);
            // second call: already built, the compiler isn't asked again
            Assert.Equal(p, ReuseShim.Locate(new[] { pack }, data, (_, _) => throw new InvalidOperationException("must not rebuild")));
            // a pack copy wins over the data-folder one
            File.WriteAllText(Path.Combine(pack, "native", "libexvs2reuse.so"), "so");
            Assert.Equal(Path.Combine(pack, "native", "libexvs2reuse.so"), ReuseShim.Locate(new[] { pack }, data));
        }
        finally { foreach (var d in new[] { pack, data }) try { Directory.Delete(d, true); } catch { } ReuseShim.ResetBuildAttempt(); }
    }

    [Fact]
    public void A_failed_build_returns_null_and_leaves_no_half_written_library()
    {
        if (OperatingSystem.IsWindows()) return;
        ReuseShim.ResetBuildAttempt();
        var data = Tmp();
        try
        {
            Assert.Null(ReuseShim.Locate(Array.Empty<string>(), data, (_, o) => { File.WriteAllText(o, "partial"); return false; }));
            Assert.False(File.Exists(Path.Combine(data, "native", "libexvs2reuse.so")));
            Assert.False(File.Exists(Path.Combine(data, "native", "libexvs2reuse.so.tmp")));
        }
        finally { try { Directory.Delete(data, true); } catch { } ReuseShim.ResetBuildAttempt(); }
    }

    [Fact]
    public void The_shim_source_has_no_game_data_and_the_pack_script_builds_it()
    {
        var root = Repo();
        var c = File.ReadAllText(Path.Combine(root, "native/linux/exvs2reuse/exvs2reuse.c"));
        Assert.Contains("SO_BINDTODEVICE", c);
        Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", c);
        Assert.DoesNotContain("vsac", c, StringComparison.OrdinalIgnoreCase);
        var rel = File.ReadAllText(Path.Combine(root, "tools/release/make-release.sh"));
        Assert.Contains("build-shim.sh", rel);
        Assert.Contains("native/libexvs2reuse.so", rel);
        Assert.True(File.Exists(Path.Combine(root, "tools/linux/build-shim.sh")));
    }

    [Fact]
    public async Task Starting_a_cab_preloads_the_shim_and_a_missing_shim_is_said_out_loud()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Tmp(); var data = Path.Combine(root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        var folder = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
        g.Add(folder, "V29");
        try
        {
            System.Diagnostics.ProcessStartInfo? seen = null;
            var with = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { seen = psi; return 1; },
                delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(data, root, folder), reuseShim: () => "/pack/native/libexvs2reuse.so");
            var r = await with.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.True(r.Single().Started);
            if (DevOverrides.HonoredInThisBuild) Assert.StartsWith(CabLauncher.LocalPlayOnly, r.Single().Message);   // the fixture exe is a local test exe: local play only (integrity gate)
            else Assert.StartsWith(GameExeTrust.WarnOfflineModified, r.Single().Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            Assert.Equal("/pack/native/libexvs2reuse.so", seen!.Environment["LD_PRELOAD"]);

            var g2 = new GameFolderService(Path.Combine(root, "data2"), running: new NoCab());
            g2.Add(Path.Combine(root, "EXVS2IB_V29"), "V29");
            var without = new CabLauncher(Path.Combine(root, "data2"), g2, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { seen = psi; return 2; },
                delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(Path.Combine(root, "data2"), root), reuseShim: () => null);
            var r2 = await without.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.True(r2.Single().Started);
            if (DevOverrides.HonoredInThisBuild) Assert.StartsWith(CabLauncher.LocalPlayOnly, r2.Single().Message);   // the fixture exe is a local test exe: local play only (integrity gate)
            else Assert.StartsWith(GameExeTrust.WarnOfflineModified, r2.Single().Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            Assert.Contains(ReuseShim.Missing, r2.Single().Message);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }
}
