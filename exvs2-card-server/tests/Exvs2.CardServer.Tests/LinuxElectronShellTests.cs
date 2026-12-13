using System.Diagnostics;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-12] Linux Client window as the bundled Electron shell (packaging/linux/electron).</summary>
public class LinuxElectronShellTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-electron-" + Guid.NewGuid().ToString("N"));
    public LinuxElectronShellTests() { Directory.CreateDirectory(_dir); LinuxElectronShell.ReadProcOverride = null; }
    public void Dispose() { LinuxElectronShell.ReadProcOverride = null; try { Directory.Delete(_dir, true); } catch (Exception) { } }

    string MakeShell(string folder, bool withApp = true)
    {
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, LinuxElectronShell.BinaryName);
        File.WriteAllText(exe, "");
        if (withApp)
        {
            var app = Path.Combine(folder, "resources", "app");
            Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(app, "package.json"), "{}");
            File.WriteAllText(Path.Combine(app, "main.js"), "");
        }
        return exe;
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) d = d.Parent;
        return d!.FullName;
    }

    [Fact]
    public void Finds_the_shell_in_the_appimage_or_next_to_the_program_only_with_its_app_folder()
    {
        var appDir = Path.Combine(_dir, "AppDir");
        var bin = Path.Combine(appDir, "usr", "bin");
        Directory.CreateDirectory(bin);
        Assert.Null(LinuxElectronShell.Find(null, appDir, bin));
        var exe = MakeShell(Path.Combine(appDir, "usr", "lib", LinuxElectronShell.DirName));
        Assert.Equal(exe, LinuxElectronShell.Find(null, appDir, bin));
        // ../lib next to the program (no $APPDIR), and a portable folder's own subfolder
        Assert.Equal(Path.GetFullPath(exe), LinuxElectronShell.Find(null, null, bin));
        var portable = Path.Combine(_dir, "portable");
        var exe2 = MakeShell(Path.Combine(portable, LinuxElectronShell.DirName));
        Assert.Equal(Path.GetFullPath(exe2), LinuxElectronShell.Find(null, null, portable));
        // without resources/app it isn't the Client's shell
        var bare = Path.Combine(_dir, "bare");
        MakeShell(Path.Combine(bare, LinuxElectronShell.DirName), withApp: false);
        Assert.Null(LinuxElectronShell.Find(null, null, bare));
    }

    [Fact]
    public void The_variable_turns_it_off_or_points_at_another_copy_and_flatpak_needs_it_explicitly()
    {
        var appDir = Path.Combine(_dir, "AppDir");
        var exe = MakeShell(Path.Combine(appDir, "usr", "lib", LinuxElectronShell.DirName));
        foreach (var off in new[] { "off", "0", "OFF", "none" }) Assert.Null(LinuxElectronShell.Find(off, appDir, _dir));
        var other = MakeShell(Path.Combine(_dir, "dev"));
        Assert.Equal(other, LinuxElectronShell.Find(other, appDir, _dir));
        Assert.Null(LinuxElectronShell.Find(Path.Combine(_dir, "missing"), appDir, _dir));
        Assert.Null(LinuxElectronShell.Find(null, appDir, _dir, inFlatpak: true));
        Assert.Equal(other, LinuxElectronShell.Find(other, appDir, _dir, inFlatpak: true));
        Assert.NotNull(exe);
    }

    [Fact]
    public void Starts_with_the_exact_loopback_url_its_own_profile_the_parent_and_pipes()
    {
        var profile = Path.Combine(_dir, "profile");
        var psi = LinuxElectronShell.StartInfo("/opt/x/exvs2-client-window", "http://127.0.0.1:41234/client/shell?to=%2F", profile, 4242, noSandbox: false);
        var a = psi.ArgumentList.ToList();
        Assert.Contains("--exvs2-url=http://127.0.0.1:41234/client/shell?to=%2F", a);
        Assert.Contains("--exvs2-parent=4242", a);
        Assert.Contains("--user-data-dir=" + profile, a);
        Assert.DoesNotContain("--no-sandbox", a);
        Assert.True(Directory.Exists(profile));
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.RedirectStandardInput);
        Assert.True(psi.RedirectStandardOutput);
        Assert.False(psi.Environment.ContainsKey("ELECTRON_RUN_AS_NODE"));
        Assert.Contains("--no-sandbox", LinuxElectronShell.StartInfo("/x", "http://localhost:1/", profile, 1, noSandbox: true).ArgumentList);
        Assert.Throws<ArgumentException>(() => LinuxElectronShell.StartInfo("/x", "https://example.com/", profile, 1, false));
        Assert.Throws<ArgumentException>(() => LinuxElectronShell.StartInfo("/x", "http://192.0.2.5:28080/", profile, 1, false));
    }

    [Fact]
    public void Run_as_node_from_the_players_environment_is_never_passed_on()
    {
        Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", "1");
        try { Assert.False(LinuxElectronShell.StartInfo("/x", "http://127.0.0.1:2/", Path.Combine(_dir, "p"), 1, false).Environment.ContainsKey("ELECTRON_RUN_AS_NODE")); }
        finally { Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null); }
    }

    [Theory]
    [InlineData("1", null, null, true)]
    [InlineData("0", "1", null, false)]
    [InlineData(null, "0", null, true)]
    [InlineData(null, null, "0", true)]
    [InlineData(null, null, "63374", false)]
    [InlineData(null, null, null, false)]
    public void No_sandbox_only_where_user_namespaces_are_turned_off(string? apparmor, string? clone, string? max, bool expected)
    {
        LinuxElectronShell.ReadProcOverride = p => p switch
        {
            "/proc/sys/kernel/apparmor_restrict_unprivileged_userns" => apparmor is null ? null : apparmor + "\n",
            "/proc/sys/kernel/unprivileged_userns_clone" => clone,
            "/proc/sys/user/max_user_namespaces" => max,
            _ => null,
        };
        Assert.Equal(expected, LinuxElectronShell.NeedsNoSandbox());
    }

    [Fact]
    public void Show_and_nav_lines()
    {
        Assert.Equal("show", LinuxElectronShell.ShowCommand(""));
        Assert.Equal("show", LinuxElectronShell.ShowCommand(null));
        Assert.Equal("show /cabs", LinuxElectronShell.ShowCommand("/cabs"));
        Assert.Equal("show", LinuxElectronShell.ShowCommand("//evil.example"));
        Assert.Equal("show", LinuxElectronShell.ShowCommand("/a\nquit"));
        Assert.Equal("/settings?x=1", LinuxElectronShell.ParseNav("nav /settings?x=1"));
        Assert.Null(LinuxElectronShell.ParseNav("nav /client/shell?to=%2F"));
        Assert.Null(LinuxElectronShell.ParseNav("hello"));
        Assert.Null(LinuxElectronShell.ParseNav(null));
    }

    [Fact]
    public void Window_kind_reads_as_the_client_window()
    {
        var b = new LinuxAppWindow.Browser("/x/exvs2-client-window", LinuxAppWindow.Kind.Electron, LinuxElectronShell.Label);
        Assert.Equal("the Client window (Electron)", b.WindowWhat);
        var psi = LinuxAppWindow.StartInfo(b, "http://127.0.0.1:5/client/shell?to=%2F", Path.Combine(_dir, "q"));
        Assert.Contains("--exvs2-parent=" + Environment.ProcessId, psi.ArgumentList);
        Assert.True(psi.RedirectStandardInput);
    }

    [Fact]
    public void Appimage_bundles_the_pinned_electron_window_and_not_webkit_by_default()
    {
        var root = Root();
        var build = File.ReadAllText(Path.Combine(root, "packaging", "appimage", "build-appimage.sh"));
        Assert.Contains("packaging/linux/electron/bundle-electron.sh", build);
        Assert.Contains("BUNDLE_WEBKIT:-0", build);
        Assert.Contains("usr/lib/exvs2-electron", build);
        var bundle = File.ReadAllText(Path.Combine(root, "packaging", "linux", "electron", "bundle-electron.sh"));
        Assert.Matches("ESHA=\"[0-9a-f]{64}\"", bundle);
        Assert.Contains("sha256sum -c", bundle);
        Assert.Contains(LinuxElectronShell.BinaryName, bundle);
        Assert.Contains("default_app.asar", bundle);
        var main = File.ReadAllText(Path.Combine(root, "packaging", "linux", "electron", "main.js"));
        Assert.Contains("nodeIntegration: false", main);
        Assert.Contains("contextIsolation: true", main);
        Assert.Contains("rl.on('close', quit)", main);
        Assert.Contains("setWindowOpenHandler", main);
        Assert.Contains("openExternal", main);
        Assert.DoesNotContain("28080", main);
    }
}
