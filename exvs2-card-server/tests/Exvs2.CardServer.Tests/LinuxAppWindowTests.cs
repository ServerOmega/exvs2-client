using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02] Linux Client window fallback when WebKitGTK isn't installed: Chromium --app or Firefox profile.</summary>
public class LinuxAppWindowTests : IDisposable
{
    public LinuxAppWindowTests()
    {
        LinuxAppWindow.WhichOverride = null;
        LinuxAppWindow.FlatpakInstalledOverride = null;
        HostProcess.WhichOverride = null;
        HostProcess.InFlatpakOverride = () => false;
    }

    public void Dispose()
    {
        LinuxAppWindow.WhichOverride = null;
        LinuxAppWindow.FlatpakInstalledOverride = null;
        HostProcess.WhichOverride = null;
        HostProcess.InFlatpakOverride = null;
    }

    [Fact]
    public void Prefers_a_firefox_family_browser_over_chromium()
    {
        LinuxAppWindow.WhichOverride = n => n is "firefox" or "chromium" or "google-chrome" ? "/usr/bin/" + n : null;
        var b = LinuxAppWindow.Find();
        Assert.NotNull(b);
        Assert.Equal(LinuxAppWindow.Kind.FirefoxProfile, b!.Kind);
        Assert.Equal("Firefox", b.Label);
        Assert.Equal("/usr/bin/firefox", b.Command);
        Assert.Contains("WebKitGTK isn't installed", b.WindowWhat);
        // Zen and the other Firefox-family names count too.
        LinuxAppWindow.WhichOverride = n => n is "zen-browser" or "brave" ? "/usr/bin/" + n : null;
        Assert.Equal("Zen", LinuxAppWindow.Find()!.Label);
    }

    [Fact]
    public void Falls_back_to_chromium_app_mode_when_no_firefox_family_browser_is_installed()
    {
        LinuxAppWindow.WhichOverride = n => n is "chromium" or "brave" ? "/usr/bin/" + n : null;
        var b = LinuxAppWindow.Find();
        Assert.NotNull(b);
        Assert.Equal(LinuxAppWindow.Kind.ChromiumApp, b!.Kind);
        Assert.Equal("Chromium", b.Label);
        Assert.Equal("/usr/bin/chromium", b.Command);
    }

    [Fact]
    public void A_firefox_family_browser_on_PATH_beats_a_chromium_flatpak()
    {
        LinuxAppWindow.WhichOverride = n => n is "firefox" or "flatpak" ? "/usr/bin/" + n : null;
        LinuxAppWindow.FlatpakInstalledOverride = _ => true;
        Assert.Equal(LinuxAppWindow.Kind.FirefoxProfile, LinuxAppWindow.Find()!.Kind);
    }

    [Fact]
    public void Uses_a_chromium_flatpak_when_no_path_browser_is_found()
    {
        LinuxAppWindow.WhichOverride = n => n == "flatpak" ? "/usr/bin/flatpak" : null;
        LinuxAppWindow.FlatpakInstalledOverride = id => id == "com.brave.Browser";
        var b = LinuxAppWindow.Find();
        Assert.NotNull(b);
        Assert.Equal("com.brave.Browser", b!.FlatpakId);
        Assert.Equal("Brave", b.Label);
        Assert.Equal(LinuxAppWindow.Kind.ChromiumApp, b.Kind);
    }

    [Fact]
    public void Returns_null_when_no_browser_is_found()
    {
        LinuxAppWindow.WhichOverride = _ => null;
        Assert.Null(LinuxAppWindow.Find());
        Assert.False(LinuxAppWindow.WindowAvailable((false, "WebKitGTK (webkit2gtk-4.1) isn't installed."), linux: true).Ok);
    }

    [Fact]
    public void WindowAvailable_keeps_a_working_system_web_view_and_uses_an_app_window_when_it_is_missing()
    {
        LinuxAppWindow.WhichOverride = n => n == "google-chrome-stable" ? "/usr/bin/google-chrome-stable" : null;
        var keep = LinuxAppWindow.WindowAvailable((true, "WebKitGTK 2.48"), linux: true);
        Assert.True(keep.Ok);
        Assert.Equal("WebKitGTK 2.48", keep.What);
        var use = LinuxAppWindow.WindowAvailable((false, "WebKitGTK isn't installed."), linux: true);
        Assert.True(use.Ok);
        Assert.Contains("Google Chrome", use.What);
    }

    [Fact]
    public void ShellUrl_only_accepts_this_Clients_loopback_address()
    {
        Assert.Equal("http://127.0.0.1:28080/client/shell?to=%2Fsettings", LinuxAppWindow.ShellUrl("http://127.0.0.1:28080", "/settings"));
        Assert.Equal("http://127.0.0.1:28080/client/shell?to=%2Fhome", LinuxAppWindow.ShellUrl("http://127.0.0.1:28080", "//evil.example"));
        Assert.Equal("", LinuxAppWindow.ShellUrl("https://example.com", "/home"));
        Assert.Equal("", LinuxAppWindow.ShellUrl("http://192.168.1.2:28080", "/home"));
    }

    [Fact]
    public void Chromium_start_uses_app_mode_and_keeps_a_path_with_spaces_as_one_argument()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2 app " + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var b = new LinuxAppWindow.Browser("/opt/Google Chrome/chrome", LinuxAppWindow.Kind.ChromiumApp, "Google Chrome");
            var psi = LinuxAppWindow.StartInfo(b, "http://127.0.0.1:28080/client/shell?to=%2Fhome", dir);
            Assert.False(psi.UseShellExecute);
            Assert.Equal("/opt/Google Chrome/chrome", psi.FileName);
            Assert.Contains("--user-data-dir=" + dir, psi.ArgumentList);
            Assert.Contains("--app=http://127.0.0.1:28080/client/shell?to=%2Fhome", psi.ArgumentList);
            Assert.Contains("--no-first-run", psi.ArgumentList);
            Assert.Contains("--class=EXVS2-Client", psi.ArgumentList);
            Assert.DoesNotContain("--profile", psi.ArgumentList);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Firefox_start_uses_its_own_profile_and_writes_first_run_prefs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-ff-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var b = new LinuxAppWindow.Browser("/usr/bin/firefox", LinuxAppWindow.Kind.FirefoxProfile, "Firefox");
            var psi = LinuxAppWindow.StartInfo(b, "http://127.0.0.1:34567/client/shell?to=%2Fhome", dir);
            Assert.Equal(new[] { "--new-instance", "--no-remote", "--profile", dir, "http://127.0.0.1:34567/client/shell?to=%2Fhome" }, psi.ArgumentList);
            var prefs = File.ReadAllText(Path.Combine(dir, "user.js"));
            Assert.Contains("checkDefaultBrowser", prefs);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Flatpak_start_exposes_the_profile_folder_to_the_sandbox()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-fp-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var b = new LinuxAppWindow.Browser("/usr/bin/flatpak", LinuxAppWindow.Kind.ChromiumApp, "Chromium", FlatpakId: "org.chromium.Chromium");
            var psi = LinuxAppWindow.StartInfo(b, "http://127.0.0.1:28080/client/shell?to=%2Fhome", dir);
            Assert.Equal("run", psi.ArgumentList[0]);
            Assert.Equal("--filesystem=" + dir + ":create", psi.ArgumentList[1]);
            Assert.Equal("org.chromium.Chromium", psi.ArgumentList[2]);
            Assert.Equal("--", psi.ArgumentList[3]);
            Assert.Contains("--app=http://127.0.0.1:28080/client/shell?to=%2Fhome", psi.ArgumentList);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StartInfo_refuses_a_non_loopback_url()
    {
        Assert.Throws<ArgumentException>(() => LinuxAppWindow.StartInfo(
            new LinuxAppWindow.Browser("/usr/bin/chromium", LinuxAppWindow.Kind.ChromiumApp, "Chromium"),
            "http://example.com/", Path.GetTempPath()));
    }

    [Fact]
    public void Client_wires_the_linux_app_window_and_open_in_browser_still_skips_shell()
    {
        string A(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        Assert.Contains("ProbeWindow", File.ReadAllText(Src("Exvs2.Client", "App.cs")));
        Assert.Contains("LinuxAppWindow.Find()", File.ReadAllText(Src("Exvs2.Client", "WebWindow.cs")));
        Assert.Contains("ShowApp", File.ReadAllText(Src("Exvs2.Client", "WebWindow.cs")));
        Assert.Contains("LinuxBundledWebKit.Prepare()", File.ReadAllText(Src("Exvs2.Client", "Program.cs")));
        Assert.Contains("window of a browser you already have", A("settings.html"));
        Assert.Contains("room ? \"room\" : SHELL ? \"shell\" : \"ui\"", A("app.js"));
    }

    static string Src(string proj, string file)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", proj))) d = d.Parent;
        return Path.Combine(d!.FullName, "src", proj, file);
    }
}
