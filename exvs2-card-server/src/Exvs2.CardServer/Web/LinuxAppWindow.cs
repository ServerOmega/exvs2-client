using System.Diagnostics;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-02] Linux: a Client window when WebKitGTK / WPE isn't there (it's optional in the AUR package and not in the
/// Flatpak runtime; the AppImage carries its own, see <see cref="LinuxBundledWebKit"/>, so it only gets here if that
/// can't load). Uses a browser the user already has: a Firefox-family one with its own profile first, else
/// Chromium-family in <c>--app</c> mode (no tab bar or address bar). The page is loaded through
/// <c>/client/shell</c> in this profile only, so Back / Reload / Open in browser show in the sidebar, and that
/// window registers as tab kind "shell" (Open in browser still opens a real browser tab). Nothing is installed
/// for the player. If no such browser is found, the caller falls back to the default browser with one plain line.
/// </summary>
public static class LinuxAppWindow
{
    /// <summary>[2026-12-12] <see cref="Kind.Electron"/>: the Client's own Electron shell (<see cref="LinuxElectronShell"/>), not a browser.</summary>
    public enum Kind { ChromiumApp, FirefoxProfile, Electron }

    /// <param name="Command">The executable (or <c>flatpak</c> when <see cref="FlatpakId"/> is set).</param>
    /// <param name="Label">A short name for the log and Settings, e.g. "Google Chrome".</param>
    public sealed record Browser(string Command, Kind Kind, string Label, string? FlatpakId = null)
    {
        /// <summary>What the Client log and Settings say, e.g. "a window of Google Chrome (WebKitGTK isn't installed)".</summary>
        public string WindowWhat => Kind == Kind.Electron ? "the Client window (Electron)" : "a window of " + Label + " (WebKitGTK isn't installed)";
        public bool IsFlatpak => !string.IsNullOrEmpty(FlatpakId);
    }

    /// <summary>Tests replace <see cref="HostProcess.Which"/> / this with a fake PATH.</summary>
    public static Func<string, string?>? WhichOverride { get; set; }
    /// <summary>Tests replace "is this Flatpak app installed?" (null = run <c>flatpak info</c>).</summary>
    public static Func<string, bool>? FlatpakInstalledOverride { get; set; }

    /// <summary>Chromium-family commands, first match wins. Names used on Arch, CachyOS, Debian, Fedora and Flatpak wrappers.</summary>
    public static readonly string[] ChromiumNames =
    [
        "chromium", "chromium-browser", "google-chrome-stable", "google-chrome", "brave-browser", "brave",
        "microsoft-edge-stable", "microsoft-edge", "vivaldi-stable", "vivaldi", "opera", "ungoogled-chromium",
        "thorium-browser", "thorium"
    ];

    public static readonly string[] FirefoxNames =
    [
        "firefox", "firefox-esr", "cachy-browser", "librewolf", "zen-browser", "zen", "floorp", "waterfox"
    ];

    /// <summary>Well-known Chromium Flatpak IDs, used only when no PATH browser was found.</summary>
    public static readonly string[] ChromiumFlatpakIds =
    [
        "org.chromium.Chromium", "com.google.Chrome", "com.brave.Browser", "com.microsoft.Edge",
        "com.github.Eloston.UngoogledChromium", "io.github.ungoogled_software.ungoogled_chromium"
    ];

    public static string LabelOf(string commandOrId) => Path.GetFileName(commandOrId) switch
    {
        "google-chrome" or "google-chrome-stable" or "com.google.Chrome" => "Google Chrome",
        "chromium" or "chromium-browser" or "org.chromium.Chromium" => "Chromium",
        "brave" or "brave-browser" or "com.brave.Browser" => "Brave",
        "microsoft-edge" or "microsoft-edge-stable" or "com.microsoft.Edge" => "Microsoft Edge",
        "vivaldi" or "vivaldi-stable" => "Vivaldi",
        "opera" => "Opera",
        "ungoogled-chromium" or "com.github.Eloston.UngoogledChromium"
            or "io.github.ungoogled_software.ungoogled_chromium" => "Ungoogled Chromium",
        "thorium" or "thorium-browser" => "Thorium",
        "firefox" or "firefox-esr" => "Firefox",
        "cachy-browser" => "Cachy Browser",
        "librewolf" => "LibreWolf",
        "zen" or "zen-browser" => "Zen",
        "floorp" => "Floorp",
        "waterfox" => "Waterfox",
        var n => n
    };

    static string? Which(string command) => (WhichOverride ?? HostProcess.Which)(command);

    /// <summary>
    /// The first usable browser on this PC, or null. Firefox-family browsers (Firefox, Zen, LibreWolf, ...) come first, then
    /// Chromium-family <c>--app</c> windows (PATH, then Flatpak): the player asked for the lighter engines before Chromium.
    /// </summary>
    public static Browser? Find()
    {
        foreach (var name in FirefoxNames)
        {
            var p = Which(name);
            if (p is not null) return new Browser(p, Kind.FirefoxProfile, LabelOf(name));
        }
        foreach (var name in ChromiumNames)
        {
            var p = Which(name);
            if (p is not null) return new Browser(p, Kind.ChromiumApp, LabelOf(name));
        }
        var flatpak = Which("flatpak");
        if (flatpak is not null)
        {
            foreach (var id in ChromiumFlatpakIds)
            {
                if (!FlatpakHas(id)) continue;
                return new Browser(flatpak, Kind.ChromiumApp, LabelOf(id), FlatpakId: id);
            }
        }
        return null;
    }

    /// <summary>
    /// The Client can show its own window: the system web view if <paramref name="systemWebView"/> is ok, else a
    /// Linux app-mode browser. The reason from the system-web-view probe is kept when neither is available.
    /// </summary>
    public static (bool Ok, string What) WindowAvailable((bool Ok, string What) systemWebView, bool? linux = null)
    {
        if (systemWebView.Ok) return systemWebView;
        if ((linux ?? OperatingSystem.IsLinux()) && Find() is { } b) return (true, b.WindowWhat);
        return systemWebView;
    }

    /// <summary>A loopback http URL on this Client, or empty if it isn't.</summary>
    public static string ShellUrl(string webUrl, string path)
    {
        var dest = TabHub.SafePath(path);
        if (string.IsNullOrEmpty(dest)) dest = ClientShell.HomePath;
        if (!Uri.TryCreate(webUrl, UriKind.Absolute, out var home) || home.Scheme != Uri.UriSchemeHttp
            || !(home.IsLoopback || home.Host == "127.0.0.1" || home.Host == "localhost"))
            return "";
        return home.GetLeftPart(UriPartial.Authority) + "/client/shell?to=" + Uri.EscapeDataString(dest);
    }

    /// <summary>Launch arguments for <paramref name="browser"/>. Never uses the shell; paths with spaces stay one argument.</summary>
    public static ProcessStartInfo StartInfo(Browser browser, string url, string profileDir)
    {
        if (browser is null) throw new ArgumentNullException(nameof(browser));
        if (browser.Kind == Kind.Electron) return LinuxElectronShell.StartInfo(browser.Command, url, profileDir, Environment.ProcessId);
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)
            && !url.StartsWith("http://localhost:", StringComparison.Ordinal))
            throw new ArgumentException("The app window only opens this Client's own loopback URL.", nameof(url));
        Directory.CreateDirectory(profileDir);
        var psi = new ProcessStartInfo(browser.Command) { UseShellExecute = false };
        if (browser.IsFlatpak)
        {
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--filesystem=" + profileDir + ":create");
            psi.ArgumentList.Add(browser.FlatpakId!);
            psi.ArgumentList.Add("--");
        }
        if (browser.Kind == Kind.ChromiumApp)
        {
            psi.ArgumentList.Add("--user-data-dir=" + profileDir);
            psi.ArgumentList.Add("--app=" + url);
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            psi.ArgumentList.Add("--disable-sync");
            psi.ArgumentList.Add("--class=EXVS2-Client");
            psi.ArgumentList.Add("--window-size=1280,860");
        }
        else
        {
            WriteFirefoxPrefs(profileDir);
            psi.ArgumentList.Add("--new-instance");
            psi.ArgumentList.Add("--no-remote");
            psi.ArgumentList.Add("--profile");
            psi.ArgumentList.Add(profileDir);
            psi.ArgumentList.Add(url);
        }
        return psi;
    }

    /// <summary>Skip Firefox's first-run and default-browser prompts in this profile only.</summary>
    public static void WriteFirefoxPrefs(string profileDir)
    {
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(profileDir, "user.js"),
            """
            user_pref("browser.shell.checkDefaultBrowser", false);
            user_pref("browser.startup.homepage_welcome_url", "");
            user_pref("startup.homepage_welcome_url", "");
            user_pref("startup.homepage_welcome_url.additional", "");
            user_pref("datareporting.policy.dataSubmissionPolicyBypassNotification", true);
            user_pref("browser.tabs.warnOnClose", false);
            user_pref("browser.sessionstore.resume_from_crash", false);
            """);
    }

    static bool FlatpakHas(string id)
    {
        if (FlatpakInstalledOverride is { } o) return o(id);
        try
        {
            string? text;
            if (HostProcess.InFlatpak)
                text = HostProcess.Run(HostProcess.Spawn, ["--host", "flatpak", "info", id], 2000);
            else
                text = HostProcess.Run("flatpak", ["info", id], 2000);
            return text is not null && !text.Contains("not installed", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("error:", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }
}
