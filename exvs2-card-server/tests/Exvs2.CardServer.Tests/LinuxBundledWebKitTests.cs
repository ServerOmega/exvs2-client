using System.Diagnostics;
using System.Runtime.InteropServices;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] The AppImage carries WebKitGTK; the PC's own is preferred; the bundle never leaks into child processes.</summary>
public class LinuxBundledWebKitTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-wk-" + Guid.NewGuid().ToString("n")[..8]);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    string MakeBundle(bool withSchemas = false)
    {
        var f = Path.Combine(_dir, "usr", "lib", LinuxBundledWebKit.BundleDirName);
        Directory.CreateDirectory(Path.Combine(f, "lib"));
        File.WriteAllText(Path.Combine(f, "lib", LinuxBundledWebKit.PreloadOrder[^1]), "x");
        File.WriteAllText(Path.Combine(f, "bundle.json"), "{\"webkitgtk\":\"2.50.6-1~deb12u2\"}");
        if (withSchemas)
        {
            Directory.CreateDirectory(Path.Combine(f, "share", "glib-2.0", "schemas"));
            File.WriteAllText(Path.Combine(f, "share", "glib-2.0", "schemas", "gschemas.compiled"), "x");
        }
        return f;
    }

    [Fact]
    public void FindFolder_uses_APPDIR_first_then_the_folder_next_to_the_program()
    {
        var f = MakeBundle();
        Assert.Equal(f, LinuxBundledWebKit.FindFolder(_dir, "/nowhere/"));
        // No APPDIR: <base>/../lib/exvs2-webkit, as in usr/bin/exvs2-client next to usr/lib.
        Assert.Equal(Path.GetFullPath(f), LinuxBundledWebKit.FindFolder(null, Path.Combine(_dir, "usr", "bin") + "/"));
        Assert.Null(LinuxBundledWebKit.FindFolder(Path.Combine(_dir, "empty"), Path.Combine(_dir, "empty", "bin") + "/"));
    }

    [Fact]
    public void FindFolder_ignores_a_half_installed_bundle()
    {
        var f = MakeBundle();
        File.Delete(Path.Combine(f, "bundle.json"));
        Assert.Null(LinuxBundledWebKit.FindFolder(_dir, "/nowhere/"));
    }

    [Theory]
    [InlineData(null, true, false)]      // this PC has WebKitGTK: use it
    [InlineData(null, false, true)]      // it has none: use the bundle
    [InlineData("auto", true, false)]
    [InlineData("system", false, false)] // forced to the PC's
    [InlineData("bundled", true, true)]  // forced to the bundle, for testing on a PC that has its own
    [InlineData("BUNDLED", true, true)]
    public void Decide_prefers_the_PCs_own_WebKitGTK_unless_told_otherwise(string? choice, bool systemHas, bool useBundle)
    {
        var p = LinuxBundledWebKit.Decide("/some/bundle", choice, systemHas);
        Assert.Equal(useBundle, p.UseBundle);
        Assert.False(string.IsNullOrWhiteSpace(p.Why));
    }

    [Fact]
    public void Decide_without_a_bundle_never_uses_one_and_says_nothing()
    {
        var p = LinuxBundledWebKit.Decide(null, "bundled", false);
        Assert.False(p.UseBundle);
        Assert.Equal("", p.Why);
    }

    [Fact]
    public void SystemHasWebKit_needs_both_WebKitGTK_4_1_and_GTK_3()
    {
        Assert.True(LinuxBundledWebKit.SystemHasWebKit(exists: _ => false,
            ldconfig: () => "\tlibwebkit2gtk-4.1.so.0 (libc6,x86-64) => /usr/lib/libwebkit2gtk-4.1.so.0\n\tlibgtk-3.so.0 (libc6,x86-64) => /usr/lib/libgtk-3.so.0\n"));
        Assert.False(LinuxBundledWebKit.SystemHasWebKit(exists: _ => false,
            ldconfig: () => "\tlibgtk-3.so.0 (libc6,x86-64) => /usr/lib/libgtk-3.so.0\n\tlibwebkit2gtk-4.0.so.37 (libc6,x86-64) => /usr/lib/libwebkit2gtk-4.0.so.37\n"));
        Assert.True(LinuxBundledWebKit.SystemHasWebKit(exists: p => p.EndsWith("/libwebkit2gtk-4.1.so.0") || p.EndsWith("/libgtk-3.so.0"), ldconfig: () => null));
        Assert.False(LinuxBundledWebKit.SystemHasWebKit(exists: p => p.EndsWith("/libgtk-3.so.0"), ldconfig: () => null));
    }

    [Fact]
    public void EnvFor_points_GLib_and_GStreamer_at_the_bundle_and_lets_the_player_override_the_renderer()
    {
        var f = MakeBundle(withSchemas: true);
        var env = LinuxBundledWebKit.EnvFor(f, _ => null).ToDictionary(k => k.Key, k => k.Value);
        Assert.Equal(Path.Combine(f, "lib", "gio", "modules"), env["GIO_MODULE_DIR"]);
        Assert.Equal("local", env["GIO_USE_VFS"]);
        Assert.Equal(Path.Combine(f, "share", "glib-2.0", "schemas"), env["GSETTINGS_SCHEMA_DIR"]);
        Assert.Equal("1", env["WEBKIT_DISABLE_DMABUF_RENDERER"]);
        Assert.DoesNotContain("LD_LIBRARY_PATH", env.Keys);
        Assert.DoesNotContain("LD_PRELOAD", env.Keys);
        var mine = LinuxBundledWebKit.EnvFor(f, n => n == "WEBKIT_DISABLE_DMABUF_RENDERER" ? "0" : null).ToDictionary(k => k.Key, k => k.Value);
        Assert.DoesNotContain("WEBKIT_DISABLE_DMABUF_RENDERER", mine.Keys);
        Assert.DoesNotContain("GSETTINGS_SCHEMA_DIR", LinuxBundledWebKit.EnvFor(MakeBundleNoSchemas(), _ => null).Select(k => k.Key));
    }

    string MakeBundleNoSchemas() { var f = Path.Combine(_dir, "plain"); Directory.CreateDirectory(f); return f; }

    [DllImport("libc", EntryPoint = "setenv")]
    static extern int SetEnv(string n, string v, int o);

    [Fact]
    public void Variables_set_natively_after_the_environment_copy_are_not_passed_to_started_programs()
    {
        if (!OperatingSystem.IsLinux()) return;
        // This is the mechanism Prepare() relies on: .NET copies the environment once; later native setenv() is seen by
        // GLib / WebKit in this process but not by Proton, Steam or a browser the Client starts.
        _ = Environment.GetEnvironmentVariables();
        Assert.Equal(0, SetEnv("EXVS2_WK_TEST_NATIVE", "leaked", 1));
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("echo \"[$EXVS2_WK_TEST_NATIVE]\"");
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        Assert.Equal("[]", o);
    }

    const string Maps =
        "7f1c20000000-7f1c24000000 r--p 00000000 08:01 11 /app/lib/libwebkit2gtk-4.1.so.0.19.9\n" +
        "7f1c24000000-7f1c28000000 r-xp 04000000 08:01 11 /app/lib/libwebkit2gtk-4.1.so.0.19.9\n" +
        "7f1c30000000-7f1c30100000 r--p 00000000 08:01 12 /app/lib/libother.so\n";

    [Fact]
    public void FindAddress_maps_a_file_offset_to_its_segment_and_protection()
    {
        var a = LinuxBundledWebKit.FindAddress(Maps, "/app/lib/libwebkit2gtk-4.1.so.0.19.9", 0x3f00123);
        Assert.Equal((0x7f1c20000000L + 0x3f00123, 1), a);
        var b = LinuxBundledWebKit.FindAddress(Maps, "/app/lib/libwebkit2gtk-4.1.so.0.19.9", 0x4000010);
        Assert.Equal((0x7f1c24000000L + 0x10, 5), b);
        Assert.Null(LinuxBundledWebKit.FindAddress(Maps, "/app/lib/libwebkit2gtk-4.1.so.0.19.9", 0x9000000));
        Assert.Null(LinuxBundledWebKit.FindAddress(Maps, "/app/lib/libnothere.so", 0x10));
    }

    [Fact]
    public void ReadPatches_reads_the_two_compiled_in_paths_from_bundle_json()
    {
        var f = MakeBundle();
        File.WriteAllText(Path.Combine(f, "bundle.json"),
            "{\"webkitgtk\":\"2.50.6-1\",\"patch\":{\"library\":\"libwebkit2gtk-4.1.so.0.19.9\",\"strings\":[" +
            "{\"offset\":66752129,\"value\":\"/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1\",\"suffix\":\"\"}," +
            "{\"offset\":67155818,\"value\":\"/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1/injected-bundle/\",\"suffix\":\"/injected-bundle/\"}]}}");
        var p = LinuxBundledWebKit.ReadPatches(f, out var lib);
        Assert.Equal("libwebkit2gtk-4.1.so.0.19.9", lib);
        Assert.Equal(2, p.Count);
        Assert.Equal(66752129, p[0].Offset);
        Assert.Equal("/injected-bundle/", p[1].Suffix);
        Assert.Empty(LinuxBundledWebKit.ReadPatches(MakeBundleNoPatch(), out _));
    }

    string MakeBundleNoPatch() { var f = MakeBundle(); File.WriteAllText(Path.Combine(f, "bundle.json"), "{\"webkitgtk\":\"1\"}"); return f; }

    [Fact]
    public void The_helper_link_fits_over_the_compiled_in_path_even_in_a_long_runtime_folder()
    {
        // WebKit's compiled-in helper folder is 40 characters; the injected-bundle path 57. The link, plus its suffix, must be shorter.
        var link = "/run/user/4294967295/" + LinuxBundledWebKit.LinkName(4194304);
        Assert.True(link.Length < "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1".Length, link);
        Assert.True((link + "/injected-bundle/").Length < "/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1/injected-bundle/".Length);
    }

    [Fact]
    public void Prepare_does_nothing_without_a_bundle()
    {
        Assert.False(LinuxBundledWebKit.Active);
        Assert.False(LinuxBundledWebKit.Prepare());
        Assert.False(LinuxBundledWebKit.Active);
    }
}
