using System.Diagnostics;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-12] Linux: the Client's own window as a small Electron shell that ships inside the AppImage
/// (packaging/linux/electron). It replaces the bundled WebKitGTK window there: Chromium draws with the GPU on every
/// driver (NVIDIA + Wayland included), the same on every distro, and nothing from the PC's WebKitGTK is used.
///
/// The Client (this process) stays the boss: it keeps the card server, the tray icon, the single-instance lock, the
/// native pickers and the updater, and starts the shell only as its window. The shell gets the exact loopback URL on its
/// command line (no fixed port), its standard input is a pipe from the Client: one line per command ("show PATH",
/// "quit"), and when the pipe closes (the Client quit, restarted for an update, or crashed) the shell quits by itself.
/// It also watches the Client's process id as a second guard. Closing the window ends the shell; the Client then stays
/// in the tray or quits, exactly like the other window kinds (Settings › This PC).
/// <c>EXVS2_ELECTRON=off</c> never uses it; <c>EXVS2_ELECTRON=/path/to/exvs2-client-window</c> uses that copy (tests, dev).
/// </summary>
public static class LinuxElectronShell
{
    public const string EnvVar = "EXVS2_ELECTRON";
    /// <summary>Folder of the shell in a package: $APPDIR/usr/lib/exvs2-electron (AppImage) or ../lib/exvs2-electron next to the program.</summary>
    public const string DirName = "exvs2-electron";
    /// <summary>The Electron executable, renamed so the process list and the task manager show what it is.</summary>
    public const string BinaryName = "exvs2-client-window";
    /// <summary>Label for Settings and the log.</summary>
    public const string Label = "the Client window";

    /// <summary>Tests: replaces reading small files under /proc (null = the real file).</summary>
    public static Func<string, string?>? ReadProcOverride { get; set; }

    static bool Off(string? v) => (v ?? "").Trim().ToLowerInvariant() is "off" or "0" or "no" or "false" or "none";

    /// <summary>
    /// The shell's executable for this install, or null. A shell is usable only when its app folder
    /// (resources/app/package.json and main.js) sits next to it. Inside a Flatpak only an explicit <paramref name="env"/>
    /// path counts (Electron there needs its own sandbox helper).
    /// </summary>
    public static string? Find(string? env, string? appDir, string baseDir, bool inFlatpak = false)
    {
        if (Off(env)) return null;
        var cands = new List<string>();
        if (!string.IsNullOrWhiteSpace(env)) cands.Add(env.Trim());
        else if (inFlatpak) return null;
        else
        {
            if (!string.IsNullOrWhiteSpace(appDir)) cands.Add(Path.Combine(appDir, "usr", "lib", DirName, BinaryName));
            cands.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "lib", DirName, BinaryName)));
            cands.Add(Path.GetFullPath(Path.Combine(baseDir, DirName, BinaryName)));
        }
        foreach (var c in cands)
        {
            try
            {
                if (!File.Exists(c)) continue;
                var app = Path.Combine(Path.GetDirectoryName(c)!, "resources", "app");
                if (File.Exists(Path.Combine(app, "package.json")) && File.Exists(Path.Combine(app, "main.js"))) return c;
            }
            catch (Exception) { }
        }
        return null;
    }

    /// <summary>The shell of this running Client (Linux only), or null.</summary>
    public static string? Find() => OperatingSystem.IsLinux()
        ? Find(Environment.GetEnvironmentVariable(EnvVar), Environment.GetEnvironmentVariable("APPDIR"), AppContext.BaseDirectory,
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLATPAK_ID")))
        : null;

    /// <summary>The shell as a window kind the Client's Linux window host understands.</summary>
    public static LinuxAppWindow.Browser? FindBrowser() => Find() is { } p ? new LinuxAppWindow.Browser(p, LinuxAppWindow.Kind.Electron, Label) : null;

    static string? ReadProc(string path)
    {
        if (ReadProcOverride is { } o) return o(path);
        try { return File.Exists(path) ? File.ReadAllText(path) : null; } catch (Exception) { return null; }
    }

    /// <summary>
    /// Chromium's sandbox needs unprivileged user namespaces when its SUID helper can't be used (an AppImage can't carry a
    /// setuid file). Some distros turn those off (Ubuntu 24.04+ AppArmor rule, older Debian sysctl); Chromium then refuses
    /// to start at all. Only then is <c>--no-sandbox</c> passed. The shell only ever loads this Client's own loopback pages
    /// and sends every other address to the browser.
    /// </summary>
    public static bool NeedsNoSandbox()
    {
        static bool Is(string? text, string v) => (text ?? "").Trim() == v;
        if (Is(ReadProc("/proc/sys/kernel/apparmor_restrict_unprivileged_userns"), "1")) return true;
        if (Is(ReadProc("/proc/sys/kernel/unprivileged_userns_clone"), "0")) return true;
        if (Is(ReadProc("/proc/sys/user/max_user_namespaces"), "0")) return true;
        return false;
    }

    /// <summary>
    /// How to start the shell for <paramref name="url"/> (a loopback /client/shell URL of this Client). Standard input is
    /// a pipe (commands, and its end means "the Client is gone"); standard output carries "nav PATH" lines back.
    /// Never uses the shell; nothing from this process's WebKit setup is passed on.
    /// </summary>
    public static ProcessStartInfo StartInfo(string shellPath, string url, string profileDir, int parentPid, bool? noSandbox = null)
    {
        if (string.IsNullOrWhiteSpace(shellPath)) throw new ArgumentException("No shell path.", nameof(shellPath));
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)
            && !url.StartsWith("http://localhost:", StringComparison.Ordinal))
            throw new ArgumentException("The Client window only opens this Client's own loopback URL.", nameof(url));
        Directory.CreateDirectory(profileDir);
        var psi = new ProcessStartInfo(shellPath)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(shellPath) ?? "/",
        };
        psi.ArgumentList.Add("--exvs2-url=" + url);
        psi.ArgumentList.Add("--exvs2-parent=" + parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--user-data-dir=" + profileDir);
        if (noSandbox ?? NeedsNoSandbox()) psi.ArgumentList.Add("--no-sandbox");
        // Would turn the shell into a plain Node.js and ignore the window entirely.
        psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
        psi.Environment.Remove("ELECTRON_NO_ATTACH_CONSOLE");
        foreach (var k in WebKitOnlyVars) psi.Environment.Remove(k);
        return psi;
    }

    /// <summary>Variables meant for WebKitGTK only; Chromium doesn't need them and they'd only confuse a bug report.</summary>
    public static readonly string[] WebKitOnlyVars = ["WEBKIT_DISABLE_DMABUF_RENDERER", "WEBKIT_DISABLE_COMPOSITING_MODE", "WEBKIT_EXEC_PATH"];

    /// <summary>The line that asks a running shell to come forward (and go to <paramref name="path"/> when it isn't empty).</summary>
    public static string ShowCommand(string? path)
    {
        var p = TabHub.SafePath(path);
        return p.Length == 0 ? "show" : "show " + p;
    }

    /// <summary>A path from a "nav PATH" line of the shell, or null for any other line.</summary>
    public static string? ParseNav(string? line)
    {
        if (line is null || !line.StartsWith("nav ", StringComparison.Ordinal)) return null;
        var p = line[4..].Trim();
        if (p.Length == 0 || p[0] != '/' || p.StartsWith("/client/shell", StringComparison.Ordinal)) return null;
        return p;
    }
}
