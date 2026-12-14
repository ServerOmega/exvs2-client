using System.Diagnostics;

namespace Exvs2.CardServer.Local.GameFiles;

public enum RunnerKind { Native, Wine, Proton, Umu }

/// <summary>Per-cab Linux runner settings (exvs2-launcher-linux's profile shape, our GPL-3.0 code).</summary>
public sealed class LinuxRunner
{
    public RunnerKind Kind { get; set; } = RunnerKind.Wine;
    /// <summary>wine binary, or the Proton folder (with its `proton` script), or umu-run.</summary>
    public string? RunnerPath { get; set; }
    public string? PrefixPath { get; set; }
    public string? SteamClientPath { get; set; }
    public Dictionary<string, string> Env { get; set; } = new();
    /// <summary>[2026-11-28] Preload the SO_REUSEADDR socket shim (on by default): without it the cab and the LM can't share UDP 48000/49000 on one PC and the cab shows 21-01.</summary>
    public bool ReuseShim { get; set; } = true;
    /// <summary>[2026-11-28] Feral GameMode for this cab: null = follow the global setting (Cabs › Linux launch).</summary>
    public bool? GameMode { get; set; }
    /// <summary>[2026-11-28] Gamescope for this cab: null = follow the global setting; otherwise this cab's own options (Enabled may be false).</summary>
    public GamescopeOptions? Gamescope { get; set; }
    /// <summary>[2026-11-28] More WINEDLLOVERRIDES entries (e.g. <c>d3d11=n,b</c>), merged with the global and cab variables, never replacing them.</summary>
    public string? ExtraDllOverrides { get; set; }

    /// <summary>[2026-11-28] Short name for the Cabs table button: a Proton folder such as GE-Proton9-27, or Wine / Proton / umu-run.</summary>
    public static string DisplayName(LinuxRunner? linux)
    {
        var kind = linux?.Kind ?? RunnerKind.Wine;
        var fallback = kind switch
        {
            RunnerKind.Proton => "Proton",
            RunnerKind.Umu => "umu-run",
            RunnerKind.Native => "Native",
            _ => "Wine",
        };
        var path = linux?.RunnerPath?.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(path)) return fallback;
        for (var p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p)?.TrimEnd('/', '\\'))
        {
            var name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) break;
            if (IsGenericRunnerPart(name)) continue;
            return name;
        }
        return fallback;
    }

    static bool IsGenericRunnerPart(string name) =>
        name is "proton" or "wine" or "wine64" or "wine32" or "umu-run" or "umu"
            or "bin" or "usr" or "local" or "opt" or "share" or "lib" or "lib64"
            or "steam" or "Steam" or "runners" or "wine-staging" or "wine-stable" or "wine-devel"
            or "compatdata" or "compatibilitytools.d";
}

/// <summary>[2026-11-28] Gamescope (Valve's micro-compositor) options for a cab launch. 0 / null = gamescope's own default.</summary>
public sealed class GamescopeOptions
{
    public bool Enabled { get; set; }
    public int? OutputWidth { get; set; }
    public int? OutputHeight { get; set; }
    public int? GameWidth { get; set; }
    public int? GameHeight { get; set; }
    public int? Refresh { get; set; }
    /// <summary>windowed, borderless or fullscreen.</summary>
    public string Window { get; set; } = "windowed";
    /// <summary>Upscale filter: linear, nearest, fsr, nis, pixel (empty = gamescope's default).</summary>
    public string? Filter { get; set; }
    /// <summary>FSR / NIS sharpness 0 (sharpest) to 20.</summary>
    public int? Sharpness { get; set; }
    /// <summary>More gamescope options, split like a shell command line (quotes allowed).</summary>
    public string? ExtraArgs { get; set; }

    public GamescopeOptions Clone() => (GamescopeOptions)MemberwiseClone();
}

/// <summary>[2026-11-28] Linux launch settings for every cab (data/linux-launch.json); each cab's own settings are layered on top.</summary>
public sealed class LinuxGlobal
{
    public Dictionary<string, string> Env { get; set; } = new();
    public bool GameMode { get; set; }
    public GamescopeOptions Gamescope { get; set; } = new();
}

/// <summary>What <see cref="CabLaunch.Compose"/> made: the process to start, plus notes for the Start result (a wrapper that was skipped).</summary>
public sealed record LaunchPlan(ProcessStartInfo Psi, IReadOnlyList<string> Notes);

/// <summary>
/// How a cab exe is started on each platform. Windows: the exe itself, working folder = game folder. Linux: through
/// Wine, Proton (`proton run`) or umu-run with a per-cab prefix, like exvs2-launcher-linux. Builds the command only;
/// the Client doesn't start cabs yet (the launcher still does), so nothing here runs a game by itself.
/// </summary>
public static class CabLaunch
{
    public static ProcessStartInfo Build(string gameFolder, string exeName, LinuxRunner? linux, bool? windows = null, string? reuseShim = null) =>
        Compose(gameFolder, exeName, linux, null, windows, reuseShim, _ => null).Psi;

    /// <summary>
    /// [2026-11-28] The full Linux launch: the runner command (wine / proton run / umu-run), the environment (runner defaults,
    /// then the global variables, then the cab's own; WINEDLLOVERRIDES and LD_PRELOAD are merged, see <see cref="LinuxEnv"/>),
    /// and the wrappers in the order they must nest: <c>gamemoderun gamescope [options] -- proton run game.exe</c>.
    /// A wrapper that is turned on but not installed (<paramref name="which"/> returns null) is left out and noted.
    /// <paramref name="global"/> null = no global settings (wrappers off). Windows: the exe itself, as before.
    /// <paramref name="tile"/>: [2026-11-28] the Arrange tile this cab will get; gamescope opens at that size (see <see cref="LinuxEnv.ForTile"/>).
    /// <paramref name="hidraw"/>: [2026-12-13] the pads plugged in that can be given to the game as raw HID; Proton / umu cabs then get
    /// <c>PROTON_ENABLE_HIDRAW</c> for them (see <see cref="LinuxEnv.WithHidraw"/>). Null = leave the environment alone.
    /// </summary>
    public static LaunchPlan Compose(string gameFolder, string exeName, LinuxRunner? linux, LinuxGlobal? global, bool? windows = null, string? reuseShim = null, Func<string, string?>? which = null, (int W, int H)? tile = null, bool? spawnOnHost = null, IReadOnlyDictionary<string, string>? extraEnv = null, Func<Exvs2.CardServer.Local.Input.HidrawPlan>? hidraw = null)
    {
        var exe = Path.Combine(gameFolder, exeName);
        var onWindows = windows ?? OperatingSystem.IsWindows();
        if (onWindows)
        {
            var wpsi = new ProcessStartInfo(exe) { WorkingDirectory = gameFolder, UseShellExecute = false };
            foreach (var (k, v) in extraEnv ?? new Dictionary<string, string>()) wpsi.Environment[k] = v;   // [2026-12-05] card handoff
            return new(wpsi, Array.Empty<string>());
        }
        which ??= Which;
        linux ??= new LinuxRunner();
        var prefix = linux.PrefixPath ?? Path.Combine(gameFolder, ".exvs2-prefix");
        ProcessStartInfo psi;
        switch (linux.Kind)
        {
            case RunnerKind.Proton:
                if (string.IsNullOrWhiteSpace(linux.RunnerPath)) throw new GameFolderException("Pick a Proton folder for this cab.");
                psi = new ProcessStartInfo(Path.Combine(linux.RunnerPath, "proton")) { ArgumentList = { "run", exe } };
                psi.Environment["STEAM_COMPAT_DATA_PATH"] = prefix;
                psi.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = linux.SteamClientPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".steam", "steam");
                break;
            case RunnerKind.Umu:
                psi = new ProcessStartInfo(linux.RunnerPath ?? "umu-run") { ArgumentList = { exe } };
                psi.Environment["WINEPREFIX"] = prefix;
                psi.Environment["GAMEID"] = "0";
                break;
            case RunnerKind.Native:
                throw new GameFolderException("The game is a Windows program; pick Wine, Proton or umu for this cab.");
            default:
                psi = new ProcessStartInfo(linux.RunnerPath ?? "wine") { ArgumentList = { exe } };
                psi.Environment["WINEPREFIX"] = prefix;
                psi.Environment["WINEARCH"] = "win64";
                break;
        }
        psi.WorkingDirectory = gameFolder;
        psi.UseShellExecute = false;
        var env = LinuxEnv.Effective(global, linux);
        // [2026-12-13 fight sticks] Proton sends every pad but DS4 / DualSense / Switch Pro through SDL, which scrambles a fight stick's button numbers.
        if (hidraw is not null && linux.Kind is RunnerKind.Proton or RunnerKind.Umu)
            LinuxEnv.WithHidraw(env, k => env.ContainsKey(k) || psi.Environment.ContainsKey(k), hidraw);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        foreach (var (k, v) in extraEnv ?? new Dictionary<string, string>()) psi.Environment[k] = v;   // [2026-12-05] card handoff (Wine/Proton pass it on)
        // [2026-11-28] Proton / Wine / umu: preload the socket shim in front of anything the user already preloads.
        if (reuseShim is { Length: > 0 } && linux.ReuseShim)
            psi.Environment["LD_PRELOAD"] = ReuseShim.Merge(reuseShim, env.TryGetValue("LD_PRELOAD", out var mine) ? mine : null, psi.Environment.TryGetValue("LD_PRELOAD", out var inherited) ? inherited : null);

        // [2026-11-28] Wrappers, innermost first: gamescope [options] -- <runner>, then gamemoderun in front of everything.
        var notes = new List<string>();
        var cmd = new List<string> { psi.FileName };
        cmd.AddRange(psi.ArgumentList);
        var scope = LinuxEnv.EffectiveGamescope(global, linux);
        if (scope is { Enabled: true } && tile is { } t) scope = LinuxEnv.ForTile(scope, t.W, t.H);   // [2026-11-28 Linux tiler] open at the tile's size
        if (scope is { Enabled: true })
        {
            if (which("gamescope") is { } gs) cmd.InsertRange(0, new[] { gs }.Concat(LinuxEnv.GamescopeArgs(scope)).Append("--"));
            else notes.Add(GamescopeMissing);
        }
        if (LinuxEnv.EffectiveGameMode(global, linux))
        {
            if (which("gamemoderun") is { } gm) cmd.Insert(0, gm);
            else notes.Add(GameModeMissing);
        }
        if (cmd.Count != psi.ArgumentList.Count + 1 || cmd[0] != psi.FileName)
        {
            psi.FileName = cmd[0];
            psi.ArgumentList.Clear();
            foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        }
        // [2026-11-29] Flatpak: Proton / gamescope / gamemoderun are host tools; start them with flatpak-spawn --host.
        if (spawnOnHost ?? HostProcess.InFlatpak)
        {
            var forward = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in env) forward[k] = v;
            foreach (var (k, v) in extraEnv ?? new Dictionary<string, string>()) forward[k] = v;
            foreach (var k in new[] { "STEAM_COMPAT_DATA_PATH", "STEAM_COMPAT_CLIENT_INSTALL_PATH", "WINEPREFIX", "WINEARCH", "GAMEID", "LD_PRELOAD", "WINEDLLOVERRIDES" })
                if (psi.Environment.TryGetValue(k, out var v) && v is not null) forward[k] = v;
            psi = HostProcess.Wrap(psi, forward);
        }
        return new(psi, notes);
    }

    public const string GameModeMissing = "GameMode is on for this cab, but gamemoderun isn't installed, so the cab starts without it. Install the gamemode package.";
    public const string GamescopeMissing = "Gamescope is on for this cab, but gamescope isn't installed, so the cab starts without it. Install the gamescope package.";

    /// <summary>Full path of <paramref name="command"/> on this PATH (no Flatpak host lookup).</summary>
    public static string? WhichOnPath(string command)
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { var p = Path.Combine(d, command); if (File.Exists(p)) return p; } catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>Full path of <paramref name="command"/> on PATH, or on the host PATH when running as a Flatpak.</summary>
    public static string? Which(string command) => HostProcess.Which(command);

    public const string NoRunner = "No runner is set for this cab and Wine isn't installed. Open this cab's Linux settings (Runner) and pick Proton, Wine or umu.";
    public const string ProtonMissing = "The Proton folder set for this cab has no proton script ({0}). Pick the Proton folder in this cab's Linux settings (Runner).";

    /// <summary>
    /// [2026-11-28] Linux: say so up front when the runner can't be found, instead of a bare "No such file or directory".
    /// A cab without any runner set falls back to plain <c>wine</c>; that command usually isn't installed on a Proton setup.
    /// </summary>
    public static void CheckRunnerAvailable(LinuxRunner? linux, bool? windows = null, Func<string, bool>? onPath = null)
    {
        if (windows ?? OperatingSystem.IsWindows()) return;
        onPath ??= OnPath;
        linux ??= new LinuxRunner();
        switch (linux.Kind)
        {
            case RunnerKind.Proton:
                if (!string.IsNullOrWhiteSpace(linux.RunnerPath) && !File.Exists(Path.Combine(linux.RunnerPath, "proton")))
                    throw new GameFolderException(string.Format(ProtonMissing, linux.RunnerPath));
                break;
            case RunnerKind.Wine:
            case RunnerKind.Umu:
                var cmd = linux.RunnerPath ?? (linux.Kind == RunnerKind.Umu ? "umu-run" : "wine");
                var bare = !cmd.Contains('/');
                if (bare ? !onPath(cmd) : !File.Exists(cmd))
                    throw new GameFolderException(linux.RunnerPath is null && linux.Kind == RunnerKind.Wine ? NoRunner : $"The runner for this cab ({cmd}) can't be found. Pick it again in this cab's Linux settings (Runner).");
                break;
        }
    }

    /// <summary>Is <paramref name="command"/> an executable somewhere on PATH?</summary>
    public static bool OnPath(string command) => Which(command) is not null;

    /// <summary>The Wine / Proton / umu prefix folder a cab uses (the cab's own <c>PrefixPath</c>, else <c>.exvs2-prefix</c>
    /// in the game folder). Null on Windows.</summary>
    public static string? PrefixFolder(string gameFolder, LinuxRunner? linux, bool? windows = null)
    {
        if (windows ?? OperatingSystem.IsWindows()) return null;
        return (linux ?? new LinuxRunner()).PrefixPath is { Length: > 0 } own ? own : Path.Combine(gameFolder, ".exvs2-prefix");
    }

    /// <summary>
    /// [2026-11-27] Proton (<c>STEAM_COMPAT_DATA_PATH</c>) and umu / Wine (<c>WINEPREFIX</c>) don't create the prefix folder
    /// itself: Proton died at once with FileNotFoundError on <c>pfx.lock</c> and nothing on screen said why. Make the
    /// folder (owner only) before each start; an existing healthy folder is left as it is. A copied prefix that lost its
    /// symbolic links (drive_c is there but steam.exe / kernel32.dll is not) is renamed aside, never deleted, and a
    /// fresh empty folder is made. Returns the folder, or null on Windows.
    /// </summary>
    public static string? EnsurePrefix(string gameFolder, LinuxRunner? linux, bool? windows = null, Func<DateTime>? now = null) =>
        PreparePrefix(gameFolder, linux, windows, now).Folder;

    /// <summary>The prefix folder and, when a broken copy was moved aside, a note for the Start result.</summary>
    public sealed record PrefixPrepare(string? Folder, string? Note);

    public const string BrokenPrefixNote = "This cab's Wine prefix was a broken copy (files Proton or Wine need were missing). It was renamed to {0} and a new empty prefix was made. The first start will be a bit slower while the prefix is built.";
    public const string BrokenPrefixMove = "Can't move this cab's broken prefix aside ({0}). Rename {1} yourself (don't delete it) and press Start again.";

    /// <summary>[2026-11-28] Like <see cref="EnsurePrefix"/>, but also returns the rename note (null when nothing was moved).</summary>
    public static PrefixPrepare PreparePrefix(string gameFolder, LinuxRunner? linux, bool? windows = null, Func<DateTime>? now = null)
    {
        var dir = PrefixFolder(gameFolder, linux, windows);
        if (dir is null) return new(null, null);
        linux ??= new LinuxRunner();
        string? note = null;
        if (Directory.Exists(dir) && IsBrokenCopiedPrefix(dir, linux.Kind))
            note = QuarantineBrokenPrefix(dir, now);
        if (Directory.Exists(dir)) return new(dir, note);
        try
        {
            CreatePrefixFolder(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new GameFolderException("Can't create the prefix folder for this cab (" + ex.Message + "). Pick a Prefix folder you can write to in the cab's Linux settings.");
        }
        return new(dir, note);
    }

    /// <summary>
    /// [2026-11-28] A prefix that was copied without symbolic links (the linked cab maker used to copy cab 1's
    /// <c>.exvs2-prefix</c>) has a real <c>drive_c</c> but is missing <c>windows/system32/kernel32.dll</c>, and for Proton
    /// also <c>steam.exe</c> (Proton launches every game through it). A fresh empty prefix has no <c>drive_c</c> yet and
    /// is left alone; a healthy prefix has those files and is left alone. Never deletes: the folder is renamed to
    /// <c>{name}.broken-yyyyMMdd-HHmmss</c>.
    /// </summary>
    public static bool IsBrokenCopiedPrefix(string prefixDir, RunnerKind kind)
    {
        if (kind == RunnerKind.Native) return false;
        var wine = kind == RunnerKind.Proton ? Path.Combine(prefixDir, "pfx") : prefixDir;
        var driveC = Path.Combine(wine, "drive_c");
        if (!Directory.Exists(driveC)) return false;
        var sys32 = Path.Combine(driveC, "windows", "system32");
        if (!File.Exists(Path.Combine(sys32, "kernel32.dll"))) return true;
        if (kind == RunnerKind.Proton && !File.Exists(Path.Combine(sys32, "steam.exe"))) return true;
        return false;
    }

    /// <summary>Rename <paramref name="prefixDir"/> to a sibling <c>.broken-…</c> folder (never delete) and make a fresh empty prefix in its place. Returns the start-receipt note.</summary>
    public static string QuarantineBrokenPrefix(string prefixDir, Func<DateTime>? now = null)
    {
        var ts = (now ?? (() => DateTime.Now))().ToString("yyyyMMdd-HHmmss");
        var dest = prefixDir + ".broken-" + ts;
        for (var n = 2; Directory.Exists(dest) || File.Exists(dest); n++)
            dest = prefixDir + ".broken-" + ts + "-" + n;
        try
        {
            Directory.Move(prefixDir, dest);
            CreatePrefixFolder(prefixDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new GameFolderException(string.Format(BrokenPrefixMove, ex.Message, prefixDir));
        }
        return string.Format(BrokenPrefixNote, dest);
    }

    internal static void CreatePrefixFolder(string dir)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// [2026-11-28] Linux: make the game's F: and G: drives resolve to the game folder inside the cab's prefix.
    /// The hook DLL redirects those two drive letters to the game folder only through <c>CreateFileA</c>, but under
    /// Wine the game opens its boot files with <c>CreateFileW</c>, so the redirect never fires, the reads of
    /// <c>F:/29/...</c> fail and the cab shows the 21-31 boot error. A dosdevices link per letter fixes it with no
    /// change to the game or the hook. Runs after <see cref="EnsurePrefix"/>, before every start; creates a link only
    /// when that letter has none (an existing link or drive is never touched or removed). Proton keeps the Wine prefix
    /// in <c>pfx</c> even before its first start, and Wine/umu use the prefix folder itself; both create the missing
    /// pieces around a dosdevices folder that is already there. Returns the letters it linked (empty on Windows).
    /// </summary>
    public static IReadOnlyList<string> EnsureGameDriveMappings(string gameFolder, LinuxRunner? linux, bool? windows = null)
    {
        if (windows ?? OperatingSystem.IsWindows()) return Array.Empty<string>();
        linux ??= new LinuxRunner();
        var prefix = PrefixFolder(gameFolder, linux, windows);
        if (prefix is null || linux.Kind == RunnerKind.Native) return Array.Empty<string>();
        var wine = linux.Kind == RunnerKind.Proton ? Path.Combine(prefix, "pfx") : prefix;
        var dos = Path.Combine(wine, "dosdevices");
        var linked = new List<string>();
        try
        {
            Directory.CreateDirectory(dos);
            RepairSystemDrives(wine, dos);
            foreach (var letter in DriveLetters)
            {
                var link = Path.Combine(dos, letter + ":");
                if (Path.Exists(link) || new FileInfo(link).LinkTarget is not null) continue; // also a dangling link
                Directory.CreateSymbolicLink(link, gameFolder);
                linked.Add(letter);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new GameFolderException("Can't set up the F: and G: drive links for this cab (" + ex.Message + "). Without them the cab shows 21-31. Check that you can write to the cab's Prefix folder.");
        }
        return linked;
    }

    /// <summary>
    /// [2026-11-28] A Wine prefix that was copied without its symbolic links (the linked cab maker copied cab 1's
    /// <c>.exvs2-prefix</c> and skipped links) has <c>drive_c</c> but no <c>c:</c> or <c>z:</c> in dosdevices, and Wine then
    /// stops with "could not load kernel32.dll". Puts back the two standard links, only where the prefix already exists
    /// (<c>drive_c</c> is there) and the link is missing; a fresh prefix is left for Proton / Wine to create.
    /// </summary>
    internal static void RepairSystemDrives(string winePrefix, string dosdevices)
    {
        if (!Directory.Exists(Path.Combine(winePrefix, "drive_c"))) return;
        void Link(string letter, string target)
        {
            var link = Path.Combine(dosdevices, letter + ":");
            if (Path.Exists(link) || new FileInfo(link).LinkTarget is not null) return;
            Directory.CreateSymbolicLink(link, target);
        }
        Link("c", "../drive_c");
        Link("z", "/");
    }

    /// <summary>The drive letters the game probes for its boot files (the hook redirects F: and G:).</summary>
    public static readonly string[] DriveLetters = { "f", "g" };
}
