using System.Runtime.InteropServices;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-03] Linux AppImage: WebKitGTK travels inside the AppImage (packaging/appimage/webkit), so the Client's own
/// window works on a PC that has no WebKitGTK, with no browser involved. The PC's own WebKitGTK is preferred when it has
/// one (it matches that PC's graphics drivers and gets its own security updates); the bundled copy is the fallback.
///
/// WebKitGTK's helper programs: a release build looks for them only at the path compiled into the library
/// (/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1) and ignores WEBKIT_EXEC_PATH, so after loading the library this class
/// rewrites those two strings in memory (the file is never changed) to a short per-run symlink to the bundle's
/// libexec/webkit2gtk-4.1 folder, made in the user's runtime folder and removed on exit. See <see cref="PatchHelperPaths"/>.
///
/// How it stays out of the way: nothing is put on <c>LD_LIBRARY_PATH</c>. Every bundled library and helper carries an
/// RPATH to the bundle's own folder, this class loads the GTK and WebKit libraries by full path before Avalonia asks
/// for them by name (the loader then reuses them), and the few variables WebKit and GLib read (helper folder, GIO
/// modules, ...) are set in this process only. .NET builds the environment of the programs it starts from a copy taken
/// before those variables are set, so Proton, gamescope, Steam and the fallback browser never see any of it.
/// Nothing is bundled that belongs to the PC: glibc, libstdc++, GPU drivers, Mesa, GL / EGL / GBM, X11, Wayland.
/// <c>EXVS2_WEBKIT=bundled</c> forces the bundled copy (to test it on a PC that has WebKitGTK), <c>EXVS2_WEBKIT=system</c>
/// never uses it.
/// </summary>
public static class LinuxBundledWebKit
{
    public const string ChoiceVar = "EXVS2_WEBKIT";
    public const string BundleDirName = "exvs2-webkit";

    /// <summary>Libraries loaded by full path, in this order, so every later by-name request finds the bundled copy.</summary>
    public static readonly string[] PreloadOrder =
    [
        "libglib-2.0.so.0", "libgobject-2.0.so.0", "libgio-2.0.so.0", "libgdk-3.so.0", "libgtk-3.so.0",
        "libsoup-3.0.so.0", "libjavascriptcoregtk-4.1.so.0", "libwebkit2gtk-4.1.so.0"
    ];

    /// <summary>What WebKitGTK 4.1 needs from the PC (the GTK stack too: the window is a GTK widget).</summary>
    public static readonly string[] SystemLibraries = ["libwebkit2gtk-4.1.so.0", "libgtk-3.so.0"];

    static readonly string[] LibDirs =
    [
        "/usr/lib", "/usr/lib64", "/lib64", "/lib", "/usr/lib/x86_64-linux-gnu", "/lib/x86_64-linux-gnu", "/usr/local/lib", "/usr/local/lib64"
    ];

    public sealed record Plan(bool UseBundle, string Why);

    /// <summary>True once the bundled libraries are loaded for this process.</summary>
    public static bool Active { get; private set; }
    /// <summary>The bundle was meant to be used but failed after its libraries were loaded: the web view must not be started from them.</summary>
    public static bool Broken { get; private set; }
    /// <summary>One plain line for the log: what was decided and why. Empty when this isn't an AppImage with a bundle.</summary>
    public static string Summary { get; private set; } = "";
    /// <summary>The bundled WebKitGTK version, e.g. "2.50.6", while <see cref="Active"/>.</summary>
    public static string? Version { get; private set; }

    /// <summary>The bundle folder of this install, or null. <paramref name="appDir"/> is $APPDIR (AppImage); else it sits at ../lib next to the program.</summary>
    public static string? FindFolder(string? appDir, string baseDir)
    {
        var cands = new List<string>();
        if (!string.IsNullOrWhiteSpace(appDir)) cands.Add(Path.Combine(appDir, "usr", "lib", BundleDirName));
        cands.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "lib", BundleDirName)));
        foreach (var c in cands)
            if (File.Exists(Path.Combine(c, "lib", PreloadOrder[^1])) && File.Exists(Path.Combine(c, "bundle.json"))) return c;
        return null;
    }

    /// <summary>Which WebKitGTK to use. Pure, for tests.</summary>
    public static Plan Decide(string? folder, string? choice, bool systemHasWebKit)
    {
        if (folder is null) return new Plan(false, "");
        switch ((choice ?? "").Trim().ToLowerInvariant())
        {
            case "system": return new Plan(false, "EXVS2_WEBKIT=system: using this PC's WebKitGTK only.");
            case "bundled": return new Plan(true, "EXVS2_WEBKIT=bundled: using the WebKitGTK that comes with this AppImage.");
        }
        return systemHasWebKit
            ? new Plan(false, "This PC has WebKitGTK, so the Client uses it (the copy in the AppImage stays unused).")
            : new Plan(true, "This PC has no WebKitGTK, so the Client uses the copy that comes with the AppImage.");
    }

    /// <summary>The variables GLib, GStreamer and WebKit read from the process environment for a bundle at <paramref name="folder"/>.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> EnvFor(string folder, Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        var l = new List<KeyValuePair<string, string>>
        {
            // GIO modules: only the bundled ones. The PC's (dconf, gvfs, ...) are built against its own, newer GLib and fail
            // to load into the bundled one. GIO_MODULE_DIR replaces the default folder, GIO_EXTRA_MODULES would only add to it.
            new("GIO_MODULE_DIR", Path.Combine(folder, "lib", "gio", "modules")),
            new("GIO_USE_VFS", "local"),
            // No GStreamer plug-ins are bundled (the UI plays no media): keep the bundled GStreamer away from the PC's
            // plug-ins, which are built against other library versions, and from forking a plug-in scanner.
            new("GST_PLUGIN_SYSTEM_PATH_1_0", Path.Combine(folder, "lib", "gstreamer-1.0")),
            new("GST_REGISTRY_FORK", "no"),
        };
        var schemas = Path.Combine(folder, "share", "glib-2.0", "schemas");
        if (File.Exists(Path.Combine(schemas, "gschemas.compiled"))) l.Add(new("GSETTINGS_SCHEMA_DIR", schemas));
        // The DMA-BUF renderer talks to the PC's GPU stack through libraries other than the ones this WebKit was
        // built with; the plain compositor path is the one that works everywhere. The player can still override it.
        if (string.IsNullOrEmpty(get("WEBKIT_DISABLE_DMABUF_RENDERER"))) l.Add(new("WEBKIT_DISABLE_DMABUF_RENDERER", "1"));
        return l;
    }

    /// <summary>Does this PC have WebKitGTK 4.1 and GTK 3? ldconfig's list first, then the usual library folders.</summary>
    public static bool SystemHasWebKit(Func<string, bool>? exists = null, Func<string?>? ldconfig = null)
    {
        exists ??= File.Exists;
        var cache = (ldconfig ?? LdconfigList)();
        foreach (var lib in SystemLibraries)
        {
            if (cache is not null && cache.Contains(lib + " ", StringComparison.Ordinal)) continue;
            var found = false;
            foreach (var d in LibDirs) if (exists(Path.Combine(d, lib))) { found = true; break; }
            if (!found && Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") is { Length: > 0 } ld)
                foreach (var d in ld.Split(':', StringSplitOptions.RemoveEmptyEntries)) if (exists(Path.Combine(d, lib))) { found = true; break; }
            if (!found) return false;
        }
        return true;
    }

    static string? LdconfigList()
    {
        foreach (var exe in new[] { "ldconfig", "/sbin/ldconfig", "/usr/sbin/ldconfig" })
        {
            var t = HostProcess.Run(exe, ["-p"], 3000);
            if (!string.IsNullOrWhiteSpace(t) && t.Contains("=>", StringComparison.Ordinal)) return t;
        }
        return null;
    }

    [DllImport("libc", EntryPoint = "setenv")]
    static extern int SetEnvNative(string name, string value, int overwrite);

    /// <summary>
    /// Call once at start, before any window code. Loads the bundled WebKitGTK for this process when the AppImage carries it
    /// and the PC has none. Never throws; <see cref="Summary"/> says what happened.
    /// </summary>
    public static bool Prepare()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var folder = FindFolder(Environment.GetEnvironmentVariable("APPDIR"), AppContext.BaseDirectory);
            var choice = Environment.GetEnvironmentVariable(ChoiceVar);
            var plan = Decide(folder, choice, folder is not null && !string.Equals(choice, "bundled", StringComparison.OrdinalIgnoreCase) && SystemHasWebKit());
            Summary = plan.Why;
            if (folder is null || !plan.UseBundle) return false;
            try { return Load(folder, plan); }
            finally { if (string.Equals(choice, "bundled", StringComparison.OrdinalIgnoreCase)) Console.Error.WriteLine("exvs2-client: " + Summary); }
        }
        catch (Exception ex)
        {
            Broken = true;
            Summary = "The bundled WebKitGTK couldn't be set up (" + ex.GetType().Name + ").";
            return false;
        }
    }

    static bool Load(string folder, Plan plan)
    {
        // .NET copies the environment for the programs it starts the first time it is asked: take that copy now,
        // so the variables set below (natively, for GLib and WebKit) are not passed on to Proton, Steam or a browser.
        _ = Environment.GetEnvironmentVariables();
        foreach (var (k, v) in EnvFor(folder))
            if (SetEnvNative(k, v, 1) != 0) { Summary = "The bundled WebKitGTK couldn't be set up (environment)."; Broken = true; return false; }
        // From here on libraries may already be loaded: if anything fails, release them and say "no web view", or
        // Avalonia would find the half-set-up copy by name and start it (without its helper programs it aborts).
        var loaded = new List<IntPtr>();
        string? fail = null;
        foreach (var so in PreloadOrder)
        {
            if (NativeLibrary.TryLoad(Path.Combine(folder, "lib", so), out var h)) loaded.Add(h);
            else { fail = "couldn't load " + so; break; }
        }
        fail ??= PatchHelperPaths(folder);
        if (fail is not null)
        {
            for (var i = loaded.Count - 1; i >= 0; i--) { try { NativeLibrary.Free(loaded[i]); } catch (Exception) { } }
            Broken = true;
            Summary = "The bundled WebKitGTK couldn't be set up (" + fail + ").";
            return false;
        }
        Version = ReadVersion(folder);
        Active = true;
        Summary = plan.Why + (Version is null ? "" : " WebKitGTK " + Version + ".");
        return true;
    }

    // ---- helper-path rewrite -------------------------------------------------------------------------------------

    [DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    static extern int MProtect(IntPtr addr, nuint len, int prot);

    /// <summary>One compiled-in path in libwebkit2gtk: where it is in the file, what it says, and what follows the new folder.</summary>
    public sealed record PathPatch(long Offset, string Value, string Suffix);

    /// <summary>Segment of <paramref name="libPath"/> that holds file offset <paramref name="fileOffset"/> in a /proc/self/maps text: its memory address, protection bits (r=1 w=2 x=4).</summary>
    public static (long Address, int Prot)? FindAddress(string mapsText, string libPath, long fileOffset)
    {
        foreach (var line in mapsText.Split('\n'))
        {
            // 7f1c2e000000-7f1c2e800000 r--p 00a35000 08:01 1234  /path/lib.so
            var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6 || parts[5].Trim() != libPath) continue;
            var range = parts[0].Split('-');
            if (range.Length != 2 || !long.TryParse(range[0], System.Globalization.NumberStyles.HexNumber, null, out var start)
                || !long.TryParse(range[1], System.Globalization.NumberStyles.HexNumber, null, out var end)
                || !long.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out var mapOffset)) continue;
            if (fileOffset < mapOffset || fileOffset >= mapOffset + (end - start)) continue;
            var p = parts[1];
            return (start + fileOffset - mapOffset, (p[0] == 'r' ? 1 : 0) | (p[1] == 'w' ? 2 : 0) | (p[2] == 'x' ? 4 : 0));
        }
        return null;
    }

    /// <summary>The compiled-in paths to rewrite, from the bundle.json written by the packaging script. Empty when it has none.</summary>
    public static IReadOnlyList<PathPatch> ReadPatches(string folder, out string library)
    {
        library = "";
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "bundle.json")));
        if (!doc.RootElement.TryGetProperty("patch", out var p)) return [];
        library = p.GetProperty("library").GetString() ?? "";
        var l = new List<PathPatch>();
        foreach (var s in p.GetProperty("strings").EnumerateArray())
            l.Add(new PathPatch(s.GetProperty("offset").GetInt64(), s.GetProperty("value").GetString()!, s.GetProperty("suffix").GetString() ?? ""));
        return l;
    }

    /// <summary>Name of the helper link in a folder: short on purpose (it must fit over the 40-character path compiled into WebKit).</summary>
    public static string LinkName(int pid) => ".exwk" + pid;

    /// <summary>
    /// A short symlink to the helper folder in the user's runtime folder (private to them), else /tmp (sticky: nobody else can
    /// replace or remove it). Null if none can be made. An existing entry of that name is only replaced if it is a link
    /// this user may delete (a leftover of a killed Client with the same process id); otherwise it is not used.
    /// </summary>
    static string? MakeHelperLink(string helperDir)
    {
        var dirs = new List<string>();
        if (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } x && Directory.Exists(x)) dirs.Add(x);
        dirs.Add("/tmp");
        foreach (var d in dirs)
        {
            try
            {
                SweepStaleLinks(d);
                var link = Path.Combine(d, LinkName(Environment.ProcessId));
                if (File.Exists(link) || Directory.Exists(link) || new FileInfo(link).LinkTarget is not null)
                {
                    if (new FileInfo(link).LinkTarget is null) continue;   // not a link: never touch it
                    File.Delete(link);
                }
                File.CreateSymbolicLink(link, helperDir);
                AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { File.Delete(link); } catch (Exception) { } };
                return link;
            }
            catch (Exception) { }
        }
        return null;
    }

    /// <summary>Remove helper links left by a Client that was killed (the process they name is gone). Only our own .exwk* symlinks.</summary>
    static void SweepStaleLinks(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFileSystemEntries(dir, ".exwk*"))
            {
                if (!int.TryParse(Path.GetFileName(f)[5..], out var pid) || pid == Environment.ProcessId) continue;
                if (new FileInfo(f).LinkTarget is null || Directory.Exists("/proc/" + pid)) continue;
                File.Delete(f);
            }
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Point WebKitGTK at the bundled helper programs: rewrite its two compiled-in paths, in memory, to a short symlink to
    /// libexec/webkit2gtk-4.1. Every byte is checked against what the packaging script recorded before it is changed, and
    /// the page protection is put back. Returns null on success, else a short reason (the caller then doesn't use the bundle).
    /// </summary>
    static string? PatchHelperPaths(string folder)
    {
        var patches = ReadPatches(folder, out var library);
        if (patches.Count == 0 || library.Length == 0) return "no helper paths recorded";
        var libPath = Path.GetFullPath(Path.Combine(folder, "lib", library));
        var maps = File.ReadAllText("/proc/self/maps");
        var link = MakeHelperLink(Path.Combine(folder, "libexec", "webkit2gtk-4.1"));
        if (link is null) return "no place for the helper link";
        foreach (var p in patches)
        {
            var want = System.Text.Encoding.UTF8.GetBytes(p.Value);
            var neu = System.Text.Encoding.UTF8.GetBytes(link + p.Suffix);
            if (neu.Length >= want.Length) return "the helper link path is too long";
            if (FindAddress(maps, libPath, p.Offset) is not { } seg) return "library not mapped";
            var addr = (IntPtr)seg.Address;
            var have = new byte[want.Length + 1];
            Marshal.Copy(addr, have, 0, have.Length);
            if (!have.AsSpan(0, want.Length).SequenceEqual(want) || have[want.Length] != 0) return "unexpected library contents";
            var page = (long)addr & ~0xFFFL;
            var len = (nuint)((((long)addr + want.Length + 1 + 0xFFF) & ~0xFFFL) - page);
            if (MProtect((IntPtr)page, len, 3) != 0) return "page protection (write)";
            try { Marshal.Copy(neu.Append((byte)0).ToArray(), 0, addr, neu.Length + 1); }
            finally { MProtect((IntPtr)page, len, seg.Prot); }
        }
        return null;
    }

    static string? ReadVersion(string folder)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "bundle.json")));
            var v = doc.RootElement.GetProperty("webkitgtk").GetString();
            return v is null ? null : v.Split('-')[0];
        }
        catch (Exception) { return null; }
    }
}
