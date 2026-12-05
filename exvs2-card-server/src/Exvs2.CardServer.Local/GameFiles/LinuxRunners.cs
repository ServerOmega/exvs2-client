using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>[2026-11-28] One Wine / Proton / umu build found on this PC, for the cab's Runner dropdown.</summary>
/// <param name="Kind">wine, proton or umu (what <see cref="LinuxRunner.Kind"/> becomes when it's picked).</param>
/// <param name="Path">The Proton folder (with its <c>proton</c> script) or the wine / umu-run binary.</param>
/// <param name="Source">Where it was found: Steam, Steam (Flatpak), Steam (Snap), Steam library, compatibilitytools.d, System, Lutris, Bottles.</param>
/// <param name="SteamRoot">The Steam folder it belongs to (Proton), for STEAM_COMPAT_CLIENT_INSTALL_PATH.</param>
public sealed record DetectedRunner(string Kind, string Name, string Path, string Source, string? Version = null, string? SteamRoot = null, string? Flavor = null, string? Real = null);

/// <summary>A launch wrapper (gamemoderun, gamescope): installed or not, and where.</summary>
public sealed record DetectedTool(string Name, bool Available, string? Path, string? Version = null);

public sealed record RunnerScan(IReadOnlyList<DetectedRunner> Runners, IReadOnlyList<string> SteamRoots, DetectedTool GameMode, DetectedTool Gamescope, DateTimeOffset At);

/// <summary>
/// [2026-11-28] Finds the Steam installs, Proton builds (Valve, GE, CachyOS, ...), system Wine and Lutris / Bottles runners
/// already on this Linux PC, plus gamemoderun and gamescope. Read-only: it only lists folders and reads small text files
/// (libraryfolders.vdf, compatibilitytool.vdf, version). Every location comes from the user's home folder, PATH or the
/// standard system folders below; nothing is hardcoded to one machine. Tests pass a fake home / PATH / system tree.
/// </summary>
public sealed class LinuxRunnerScanner
{
    public string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary>XDG_DATA_HOME (default ~/.local/share).</summary>
    public string? DataHome { get; init; } = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
    public IReadOnlyList<string> PathDirs { get; init; } = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
    /// <summary>System-wide Steam compatibility tool folders (distro packages of Proton-GE / CachyOS put them here).</summary>
    public IReadOnlyList<string> SystemCompatDirs { get; init; } = new[] { "/usr/share/steam/compatibilitytools.d", "/usr/local/share/steam/compatibilitytools.d" };
    /// <summary>Wine builds installed outside PATH (WineHQ packages: /opt/wine-staging, /opt/wine-stable, /opt/wine-devel).</summary>
    public IReadOnlyList<string> OptWineDirs { get; init; } = new[] { "/opt/wine-staging", "/opt/wine-stable", "/opt/wine-devel" };
    /// <summary>Runs <c>gamescope --version</c> and similar; tests turn it off.</summary>
    public Func<string, string?>? VersionOf { get; init; }

    private string Data => string.IsNullOrWhiteSpace(DataHome) ? System.IO.Path.Combine(Home, ".local", "share") : DataHome!;

    public RunnerScan Scan()
    {
        var runners = new List<DetectedRunner>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(DetectedRunner r) { var real = Real(r.Path); if (seen.Add(real)) runners.Add(r with { Real = real }); }

        var roots = SteamRoots();
        foreach (var (root, label) in roots)
        {
            foreach (var lib in Libraries(root))
            {
                var common = System.IO.Path.Combine(lib, "steamapps", "common");
                foreach (var d in Dirs(common).Where(d => System.IO.Path.GetFileName(d).StartsWith("Proton", StringComparison.OrdinalIgnoreCase)))
                    if (IsProton(d)) Add(Proton(d, Same(lib, root) ? label : "Steam library", root));
            }
            foreach (var d in Dirs(System.IO.Path.Combine(root, "compatibilitytools.d")))
                if (IsProton(d)) Add(Proton(d, "compatibilitytools.d", root));
        }
        var firstRoot = roots.Count > 0 ? roots[0].Root : null;
        foreach (var sys in SystemCompatDirs)
            foreach (var d in Dirs(sys))
                if (IsProton(d)) Add(Proton(d, "compatibilitytools.d (system)", firstRoot));

        // System Wine: PATH first, then the WineHQ /opt builds.
        foreach (var cmd in new[] { "wine", "wine64", "wine-staging", "wine-stable", "wine-development" })
            if (Which(cmd) is { } p) Add(new("wine", cmd == "wine" ? "Wine (system)" : cmd + " (system)", p, "System", WineVersion(p)));
        foreach (var opt in OptWineDirs)
            foreach (var bin in new[] { "wine", "wine64" })
            {
                var p = System.IO.Path.Combine(opt, "bin", bin);
                if (IsFile(p)) { Add(new("wine", System.IO.Path.GetFileName(opt) + " (" + bin + ")", p, "System")); break; }
            }

        // Lutris and Bottles runner folders (native and Flatpak).
        foreach (var (dir, source) in new[]
        {
            (System.IO.Path.Combine(Data, "lutris", "runners", "wine"), "Lutris"),
            (System.IO.Path.Combine(Data, "lutris", "runners", "proton"), "Lutris"),
            (System.IO.Path.Combine(Home, ".var", "app", "net.lutris.Lutris", "data", "lutris", "runners", "wine"), "Lutris (Flatpak)"),
            (System.IO.Path.Combine(Data, "bottles", "runners"), "Bottles"),
            (System.IO.Path.Combine(Home, ".var", "app", "com.usebottles.bottles", "data", "bottles", "runners"), "Bottles (Flatpak)"),
        })
            foreach (var d in Dirs(dir))
            {
                if (IsProton(d)) { Add(Proton(d, source, firstRoot)); continue; }
                var wine = new[] { "wine", "wine64" }.Select(b => System.IO.Path.Combine(d, "bin", b)).FirstOrDefault(IsFile);
                if (wine is not null) Add(new("wine", System.IO.Path.GetFileName(d), wine, source));
            }

        if (Which("umu-run") is { } umu) Add(new("umu", "umu-run", umu, "System"));

        var gm = Which("gamemoderun");
        var gs = Which("gamescope");
        return new RunnerScan(runners, roots.Select(r => r.Root).ToList(),
            new DetectedTool("gamemoderun", gm is not null, gm),
            new DetectedTool("gamescope", gs is not null, gs, gs is null ? null : FirstLine(VersionOf?.Invoke(gs))),
            DateTimeOffset.Now);
    }

    /// <summary>Steam installs, the native one first. The ~/.steam/steam and ~/.steam/root links usually point at
    /// ~/.local/share/Steam: the same folder is listed once.</summary>
    public IReadOnlyList<(string Root, string Label)> SteamRoots()
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (p, label) in new[]
        {
            (System.IO.Path.Combine(Data, "Steam"), "Steam"),
            (System.IO.Path.Combine(Home, ".local", "share", "Steam"), "Steam"),
            (System.IO.Path.Combine(Home, ".steam", "steam"), "Steam"),
            (System.IO.Path.Combine(Home, ".steam", "root"), "Steam"),
            (System.IO.Path.Combine(Home, ".steam", "debian-installation"), "Steam"),
            (System.IO.Path.Combine(Home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"), "Steam (Flatpak)"),
            (System.IO.Path.Combine(Home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"), "Steam (Flatpak)"),
            (System.IO.Path.Combine(Home, "snap", "steam", "common", ".local", "share", "Steam"), "Steam (Snap)"),
        })
        {
            if (!Directory.Exists(p)) continue;
            if (!Directory.Exists(System.IO.Path.Combine(p, "steamapps")) && !Directory.Exists(System.IO.Path.Combine(p, "compatibilitytools.d"))) continue;
            if (seen.Add(Real(p))) list.Add((p, label));
        }
        return list;
    }

    /// <summary>The Steam folder itself plus every library in its libraryfolders.vdf (steamapps/ first, then the old config/ copy).</summary>
    public static IReadOnlyList<string> Libraries(string steamRoot)
    {
        var libs = new List<string> { steamRoot };
        foreach (var vdf in new[] { System.IO.Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"), System.IO.Path.Combine(steamRoot, "config", "libraryfolders.vdf") })
        {
            string text;
            try { if (!File.Exists(vdf) || new FileInfo(vdf).Length > 1_000_000) continue; text = File.ReadAllText(vdf); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var p in LibraryPaths(text))
                if (Directory.Exists(p) && !libs.Any(l => Same(l, p))) libs.Add(p);
        }
        return libs;
    }

    /// <summary>The "path" values of a libraryfolders.vdf (new format), or the bare numbered values (old format).</summary>
    public static IReadOnlyList<string> LibraryPaths(string vdf)
    {
        var list = new List<string>();
        foreach (Match m in Regex.Matches(vdf, "\"(path|\\d+)\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\""))
        {
            var v = m.Groups[2].Value.Replace("\\\\", "\\");
            if (v.StartsWith('/') && !list.Contains(v)) list.Add(v);
        }
        return list;
    }

    private static bool IsProton(string dir) => IsFile(System.IO.Path.Combine(dir, "proton"));

    private static DetectedRunner Proton(string dir, string source, string? steamRoot)
    {
        var name = System.IO.Path.GetFileName(dir.TrimEnd('/'));
        try
        {
            var vdf = System.IO.Path.Combine(dir, "compatibilitytool.vdf");
            if (File.Exists(vdf) && new FileInfo(vdf).Length < 65536 && Regex.Match(File.ReadAllText(vdf), "\"display_name\"\\s+\"([^\"]+)\"") is { Success: true } dn)
                name = dn.Groups[1].Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        string? version = null;
        try
        {
            var vf = System.IO.Path.Combine(dir, "version");
            if (File.Exists(vf) && new FileInfo(vf).Length < 4096)
            {
                var parts = File.ReadAllText(vf).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                version = parts.Length > 1 ? parts[^1] : parts.FirstOrDefault();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new("proton", name, dir, source, version, steamRoot, Flavor(name + " " + version));
    }

    /// <summary>GE, CachyOS, Experimental or plain Valve Proton (for the label only).</summary>
    public static string Flavor(string nameAndVersion)
    {
        var s = nameAndVersion.ToLowerInvariant();
        if (s.Contains("cachyos")) return "CachyOS";
        if (Regex.IsMatch(s, @"(^|[^a-z])ge([^a-z]|$)") || s.Contains("ge-proton") || s.Contains("proton-ge")) return "GE";
        if (s.Contains("experimental")) return "Experimental";
        if (s.Contains("hotfix")) return "Hotfix";
        if (s.Contains("tkg")) return "TKG";
        return "Valve";
    }

    private static string? WineVersion(string path) => null;   // running wine --version can create a prefix; not done

    /// <summary>Override for tests or Flatpak host lookup (<see cref="HostProcess.Which"/>).</summary>
    public Func<string, string?>? ResolveCommand { get; init; }

    public string? Which(string cmd)
    {
        if (ResolveCommand is { } r) return r(cmd);
        foreach (var d in PathDirs)
        {
            try { var p = System.IO.Path.Combine(d, cmd); if (IsFile(p)) return p; } catch (ArgumentException) { }
        }
        return null;
    }

    internal static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"gamescope version (\S+)");
        return m.Success ? m.Groups[1].Value : s.Split('\n')[0].Trim();
    }

    private static bool IsFile(string p) { try { return File.Exists(p); } catch { return false; } }

    private static IEnumerable<string> Dirs(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToArray() : Array.Empty<string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    private static bool Same(string a, string b) => Real(a) == Real(b);

    /// <summary>The folder with symbolic links resolved (each part of the path), so linked copies are listed once.</summary>
    public static string Real(string path)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path).TrimEnd('/');
            if (full.Length == 0) return "/";
            var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cur = "/";
            for (var i = 0; i < parts.Length; i++)
            {
                var next = System.IO.Path.Combine(cur, parts[i]);
                for (var hops = 0; hops < 16; hops++)
                {
                    FileSystemInfo fi = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                    var target = fi.LinkTarget;
                    if (target is null) break;
                    next = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(target) ? target : System.IO.Path.Combine(cur, target)).TrimEnd('/');
                    if (next.Length == 0) next = "/";
                }
                cur = next;
            }
            return cur;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return path; }
    }
}

/// <summary>[2026-11-28] Caches the scan for the Cabs page (a refresh button forces a new one).</summary>
public sealed class LinuxRunnerCache
{
    private readonly Func<RunnerScan> _scan;
    private readonly TimeSpan _ttl;
    private readonly object _gate = new();
    private RunnerScan? _last;
    public LinuxRunnerCache(Func<RunnerScan>? scan = null, TimeSpan? ttl = null)
    {
        _scan = scan ?? (() => new LinuxRunnerScanner
        {
            VersionOf = HostProcess.InFlatpak ? p => HostProcess.Run(HostProcess.Spawn, new[] { "--host", p, "--version" }, 2000) : GamescopeVersion,
            ResolveCommand = HostProcess.InFlatpak ? HostProcess.Which : null,
        }.Scan());
        _ttl = ttl ?? TimeSpan.FromMinutes(2);
    }

    public RunnerScan Get(bool refresh = false)
    {
        lock (_gate)
        {
            if (!refresh && _last is not null && DateTimeOffset.Now - _last.At < _ttl) return _last;
            return _last = _scan();
        }
    }

    /// <summary><c>gamescope --version</c>, 2 s at most (prints to stderr).</summary>
    public static string? GamescopeVersion(string path)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(path) { ArgumentList = { "--version" }, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return null;
            var err = p.StandardError.ReadToEndAsync(); var outp = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(2000)) { try { p.Kill(true); } catch { } return null; }
            return (outp.Result + "\n" + err.Result).Trim();
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }
}
