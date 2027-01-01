using System.Diagnostics;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>Per-cab launch settings (data/cab-launch.json): Linux runner only; Windows starts the exe itself.</summary>
public sealed class CabLaunchProfile
{
    public string Name { get; set; } = "";
    public LinuxRunner? Linux { get; set; }
}

public sealed record CabLaunchReceipt(string Name, bool Started, string Message);

/// <summary>
/// Starts cabs from their own game folders, only when the operator presses Start (window or web UI). Order is always
/// card server → LM/relay → cabs: <c>ready</c> is awaited before the first cab and checked again before each next
/// one. The exe is always <c>vsac29_Release.exe</c> in that folder (never a typed command, never Server.exe or the game
/// LM). A cab already running from that exact path is skipped. Tests inject the starter; nothing here runs by itself.
/// </summary>
public sealed class CabLauncher
{
    /// <summary>Start of the Play message for a cab that failed the file check: it plays local matches only.</summary>
    public const string LocalPlayOnly = "Started for local play only. ";

    public const int MaxCabs = 16;
    private readonly GameFolderService _games;
    private readonly IExeRunningCheck _running;
    private readonly Func<ProcessStartInfo, TimeSpan, CabStartResult> _start;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTime> _recent = new();
    private readonly object _fileGate = new();
    private readonly Func<DateTime> _now;
    private readonly Func<string?> _shim;
    private readonly bool _checkRunner;
    private readonly string _globalFile;
    private readonly Func<string, string?> _which;
    /// <summary>[2026-12-13 fight sticks] The pads that can be given to the game as raw HID (Linux, Proton / umu). Tests replace it.</summary>
    public Func<Exvs2.CardServer.Local.Input.HidrawPlan>? HidrawPads { get; set; } = OperatingSystem.IsLinux() ? Exvs2.CardServer.Local.Input.LinuxHidraw.Detect : null;
    /// <summary>[2026-11-28 Linux tiler] (folder id, ids being started) → the Arrange tile size for gamescope, or null.</summary>
    public Func<string, IReadOnlyList<string>, (int W, int H)?>? GamescopeTile { get; set; }
    private (int W, int H)? TileFor(string id, IReadOnlyList<string> starting)
    {
        if (OperatingSystem.IsWindows() || GamescopeTile is null) return null;
        try { return GamescopeTile(id, starting); } catch (Exception) { return null; }
    }
    /// <summary>[2026-11-27 plan §9.4] hook DLL hash check before each cab starts.</summary>
    public HookTrust Hooks { get; }
    /// <summary>[2026-12-06] bngrw.dll allowlist check before each cab starts (read only; never installs or replaces the file).</summary>
    public CardReaderTrust CardReaders { get; }
    /// <summary>[2026-12-06 game exe allowlist] game exe check before each cab starts (read only; never replaces or restores the exe).</summary>
    public GameExeTrust GameExes { get; }
    /// <summary>The official LM exe the Client would start (only in Official LM mode), or null. A modified one stops an online start
    /// like a modified cab exe does. Set by the Client.</summary>
    public Func<string?>? OfficialLmExePath { get; set; }
    /// <summary>When set, the shipped hook is installed or updated (existing DLL renamed) before the official-hook check, unless that cab is already running.</summary>
    public HookDllSettings? Installer { get; set; }
    /// <summary>[2026-12-05] The card handoff value for this cab's environment (see <see cref="CardHandoff"/>), or null to
    /// leave the cab on its card.ini. Called once per start; a start that fails gives the value to <see cref="HandoffUnused"/>.</summary>
    public Func<GameFolderEntry, string?>? CardHandoffFor { get; set; }
    public Action<string>? HandoffUnused { get; set; }
    /// <summary>When this returns true for a folder name, an official hook is required to start (online / matchmaking). Offline starts with a warning.</summary>
    public Func<string, bool>? OfficialHookRequiredFor { get; set; }

    /// <summary>[2026-12-13] An out-of-date Client gives cabs no online matchmaker (see <see cref="Update.OutdatedClient"/>). When this returns a line, Play
    /// still starts the cab and says it is for offline play only. Null or null result = nothing to say.</summary>
    public Func<string?>? OutdatedNote { get; set; }

    /// <summary>When this returns a line, Play still starts the cab and says it is for offline play only because this PC is banned.</summary>
    public Func<string?>? BanNote { get; set; }

    public CabLauncher(string dataDir, GameFolderService games, IExeRunningCheck? running = null, Func<ProcessStartInfo, int?>? start = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTime>? now = null, HookTrust? hooks = null,
        Func<ProcessStartInfo, TimeSpan, CabStartResult>? startWatch = null, Func<string?>? reuseShim = null, Func<string, string?>? which = null)
    {
        _which = which ?? CabLaunch.Which;
        _globalFile = Path.Combine(dataDir, "linux-launch.json");
        _checkRunner = startWatch is null && start is null;   // tests inject a starter: nothing real is run, so no runner is needed
        _shim = reuseShim ?? (() => ReuseShim.Locate(new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) ?? "" }, dataDir));
        Hooks = hooks ?? new HookTrust(dataDir);
        CardReaders = new CardReaderTrust(dataDir);
        GameExes = new GameExeTrust(dataDir);
        _games = games;
        _running = running ?? new ExactExeRunningCheck();
        _file = Path.Combine(dataDir, "cab-launch.json");
        _start = startWatch ?? (start is null ? StartProcess : ((psi, _) => new CabStartResult(start(psi), false, null, null)));
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTime.UtcNow);
        _games.Renamed += (_, oldName, newName) => RenameProfile(oldName, newName);
    }

    /// <summary>A game folder's label changed: its launch profile (keyed by the label) follows.</summary>
    private void RenameProfile(string oldName, string newName)
    {
        lock (_fileGate)
        {
            List<CabLaunchProfile> all;
            try { all = Profiles().ToList(); } catch (GameFolderException) { return; }
            var p = all.FirstOrDefault(x => x.Name == oldName);
            if (p is null) return;
            p.Name = newName;
            all.RemoveAll(x => x != p && x.Name == newName);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, ParityJson.Options));
            File.Move(tmp, _file, true);
        }
    }

    /// <summary>[2026-11-27] Outcome of starting a cab process. <see cref="ExitedEarly"/> means it quit within the
    /// short watch window (Proton missing its prefix folder used to die at once with nothing on screen).</summary>
    public sealed record CabStartResult(int? Pid, bool ExitedEarly, int? ExitCode, string? Output);

    /// <summary>How long Linux waits after start to see if Proton / Wine / umu already quit (Windows does not wait).</summary>
    public static readonly TimeSpan EarlyExitWait = TimeSpan.FromMilliseconds(2500);

    public static string EarlyExitMessage(int? exitCode, string? output)
    {
        var msg = "Didn't stay running: the runner exited" + (exitCode is int c ? " with code " + c : "") + ".";
        if (!string.IsNullOrWhiteSpace(output)) msg += " " + TrimOutput(output);
        return msg;
    }

    internal static string TrimOutput(string s)
    {
        var t = new string(s.Where(c => !char.IsControl(c) || c == '\n' || c == '\t').ToArray()).Trim();
        return t.Length <= 800 ? t : t[..800] + "...";
    }

    private static CabStartResult StartProcess(ProcessStartInfo psi, TimeSpan wait)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardError = true;
        psi.RedirectStandardOutput = true;
        var p = Process.Start(psi) ?? throw new IOException("The cab didn't start.");
        GameFiles.CabRunningCheck.ForgetProcessList();   // the next look at running cabs sees this one
        var buf = new System.Text.StringBuilder();
        void append(string? line)
        {
            if (string.IsNullOrEmpty(line) || buf.Length >= 1200) return;
            if (buf.Length > 0) buf.Append('\n');
            buf.Append(line);
        }
        p.OutputDataReceived += (_, e) => { try { append(e.Data); } catch { } };
        p.ErrorDataReceived += (_, e) => { try { append(e.Data); } catch { } };
        try { p.BeginOutputReadLine(); p.BeginErrorReadLine(); } catch { }
        var ms = wait <= TimeSpan.Zero ? 0 : (int)Math.Clamp(wait.TotalMilliseconds, 0, 10_000);
        if (ms > 0 && p.WaitForExit(ms))
        {
            try { p.WaitForExit(); } catch { } // let async readers finish
            return new(p.Id, true, p.ExitCode, TrimOutput(buf.ToString()));
        }
        return new(p.Id, false, null, null);
    }

    public static string ExeIn(string folder) => Path.Combine(folder, ExactExeRunningCheck.CabExe);

    public IReadOnlyList<CabLaunchProfile> Profiles()
    {
        lock (_fileGate)
        {
            if (!File.Exists(_file)) return Array.Empty<CabLaunchProfile>();
            try { return JsonSerializer.Deserialize<List<CabLaunchProfile>>(File.ReadAllText(_file), ParityJson.Options) ?? new(); }
            catch (JsonException) { throw new GameFolderException("The cab launch profiles are damaged. Repair cab-launch.json before launching cabs."); }
        }
    }

    public void SaveProfile(CabLaunchProfile p)
    {
        p.Name = _games.Find(p.Name).Name;   // the page may send the stable id; profiles are stored by label
        if (p.Linux is { } l)
        {
            l.Env ??= new();
            if (!Enum.IsDefined(l.Kind) || l.Kind == RunnerKind.Native) throw new GameFolderException("Pick Wine, Proton or umu for this cab.");
            static bool Full(string? v) => string.IsNullOrEmpty(v) || v.Length <= 1024 && !v.Contains('\0') && Path.IsPathFullyQualified(v);
            var bareCommand = l.RunnerPath is { Length: > 0 and <= 64 } r && l.Kind != RunnerKind.Proton && r.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
            if (!(bareCommand || Full(l.RunnerPath)) || !Full(l.PrefixPath) || !Full(l.SteamClientPath))
                throw new GameFolderException("Use full paths for the runner, prefix and Steam folders (or a plain command name like wine).");
            if (l.Env.Count > 32 || l.Env.Any(kv => kv.Key.Length is 0 or > 64 || kv.Value.Length > 1024 || kv.Key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')) || kv.Value.Contains('\0')))
                throw new GameFolderException("Environment names are letters, digits and _; up to 32 entries.");
            if ((LinuxEnv.CheckDllOverrides(l.ExtraDllOverrides) ?? LinuxEnv.CheckGamescope(l.Gamescope)) is { } bad) throw new GameFolderException(bad);
            if (string.IsNullOrWhiteSpace(l.ExtraDllOverrides)) l.ExtraDllOverrides = null;
        }
        lock (_fileGate)
        {
            var all = Profiles().Where(x => x.Name != p.Name).Append(p).ToList();
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, ParityJson.Options));
            File.Move(tmp, _file, true);
        }
    }

    /// <summary>
    /// [2026-11-28] The Linux runner dialog's Save. <paramref name="envEdited"/> false (an older page that always posted
    /// <c>env: {}</c>, or any save without the variables editor) keeps the saved variables and merges the posted ones in
    /// (<see cref="LinuxEnv.KeepSaved"/>), so the AMD fix's WINEDLLOVERRIDES and the shim's LD_PRELOAD survive a Save.
    /// True: the page showed every saved variable and sends the full list back, which replaces it.
    /// </summary>
    public void SaveFromPage(CabLaunchProfile p, bool envEdited)
    {
        if (p.Linux is { } l && !envEdited)
        {
            string name;
            try { name = _games.Find(p.Name).Name; } catch (GameFolderException) { name = p.Name; }
            var saved = Profiles().FirstOrDefault(x => x.Name == name)?.Linux;
            l.Env = LinuxEnv.KeepSaved(saved?.Env, l.Env);
        }
        SaveProfile(p);
    }

    /// <summary>[2026-11-28] Linux launch settings for every cab (Cabs › Linux launch). Missing file = defaults (nothing extra).</summary>
    public LinuxGlobal Global()
    {
        lock (_fileGate)
        {
            if (!File.Exists(_globalFile)) return new LinuxGlobal();
            try
            {
                var g = JsonSerializer.Deserialize<LinuxGlobal>(File.ReadAllText(_globalFile), ParityJson.Options) ?? new();
                g.Env ??= new(); g.Gamescope ??= new();
                return g;
            }
            catch (JsonException) { throw new GameFolderException("The Linux launch settings are damaged. Repair linux-launch.json or save them again."); }
        }
    }

    public void SaveGlobal(LinuxGlobal g)
    {
        g.Env ??= new(); g.Gamescope ??= new();
        if ((LinuxEnv.CheckEnv(g.Env) ?? LinuxEnv.CheckGamescope(g.Gamescope)) is { } bad) throw new GameFolderException(bad);
        lock (_fileGate)
        {
            var tmp = _globalFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(g, ParityJson.Options));
            File.Move(tmp, _globalFile, true);
        }
    }

    /// <summary>[2026-11-28] What Start would run for this cab with these (maybe unsaved) settings: command line, environment
    /// it adds, and notes. Builds only; nothing is started and no prefix is made.</summary>
    public LaunchPlan Preview(string name, LinuxRunner? linux, LinuxGlobal? global = null)
    {
        var g = _games.Find(name);
        var shim = linux?.ReuseShim == false ? null : _shim();
        return CabLaunch.Compose(g.Path, ExactExeRunningCheck.CabExe, linux, global ?? Global(), windows: false, reuseShim: shim, which: _which, tile: TileFor(g.Id, Array.Empty<string>()), hidraw: HidrawPads);
    }

    /// <summary>What the page shows per cab: running or not, startable or why not. Never serials or card values.</summary>
    public IReadOnlyList<object> State()
    {
        var profiles = Profiles();
        return _games.List().Select(g =>
        {
            var exe = ExeIn(g.Path);
            var exists = File.Exists(exe);
            string? running = null;
            try { running = exists ? _running.Running(exe) : null; } catch { running = "can't tell if it runs"; }
            var linux = OperatingSystem.IsWindows() ? null : profiles.FirstOrDefault(p => p.Name == g.Name)?.Linux;
            return (object)new
            {
                g.Id, g.Name, g.Path, exists = Directory.Exists(g.Path), missing = GameFolderService.IsMissing(g), exeFound = exists, running, starting = Recent(exe), launchWithPlay = g.LaunchWithPlay, startWithoutLm = g.StartWithoutLm,
                useGamePad = GameFolderService.ReadUseGamePad(g.Path), seat = GameFolderService.ReadSeat(g.Path), folder = CabOrder.Leaf(g.Path),
                runner = OperatingSystem.IsWindows() ? "windows" : (linux?.Kind ?? RunnerKind.Wine).ToString().ToLowerInvariant(),
                runnerLabel = OperatingSystem.IsWindows() ? "Windows" : LinuxRunner.DisplayName(linux),
                runnerPath = OperatingSystem.IsWindows() ? null : linux?.RunnerPath,
            };
        }).ToList();
    }

    /// <summary>[2026-11-27 arrange cabs] Raised after a start pass that started at least one cab (auto-arrange listens).</summary>
    public event Action<IReadOnlyList<CabLaunchReceipt>>? Launched;

    /// <summary>[2026-12-06] Called for each cab a start pass is about to launch (the red banner uses it to show a dismissed problem again).</summary>
    public Action<GameFolderEntry>? OnCabStart { get; set; }

    /// <summary>True while StartAsync is launching cabs (the updater waits for it).</summary>
    public bool Starting => _gate.CurrentCount == 0;

    /// <summary>
    /// Why a cab from a configured game folder is running, using the same exact-path check as the Cabs page
    /// (<see cref="IExeRunningCheck"/>). Null = none of those cabs are running.
    /// </summary>
    public string? RunningCab()
    {
        foreach (var g in _games.List())
        {
            var exe = ExeIn(g.Path);
            if (!File.Exists(exe)) continue;
            try { if (_running.Running(exe) is { } why) return why; }
            catch { return "can't tell if a cab is running"; }
        }
        return null;
    }

    /// <summary>[2026-11-27] When this Client last started a cab (UTC), for the "LM has not heard the cab" hint.</summary>
    public DateTime? LastStartedUtc()
    {
        lock (_recent) return _recent.Count == 0 ? null : _recent.Values.Max();
    }

    /// <summary>How many configured game-folder cabs are running (same exact-path check as the Cabs page).</summary>
    public int RunningCount()
    {
        var n = 0;
        foreach (var g in _games.List())
        {
            var exe = ExeIn(g.Path);
            if (!File.Exists(exe)) continue;
            try { if (_running.Running(exe) is not null) n++; }
            catch { }
        }
        return n;
    }

    /// <summary>The cab was closed on purpose (seat change): it may be started again right away.</summary>
    public void Closed(string exe) { lock (_recent) _recent.Remove(Norm(exe)); }

    private bool Recent(string exe) { lock (_recent) return _recent.TryGetValue(Norm(exe), out var at) && _now() - at < TimeSpan.FromSeconds(20); }
    private static string Norm(string p) => ExactExeRunningCheck.Norm(p);

    /// <summary>
    /// [2026-11-28] A cab with no launch profile of its own (every new linked cab) starts like the cab it was made from.
    /// Without this it fell back to plain <c>wine</c> (usually not installed), so only the main cab ever launched on Linux.
    /// Order: the profile saved for this cab; else the one of the folder its <c>data</c> link points into; else the only
    /// distinct runner among the other cabs. The copy keeps the runner, Steam folder, environment and shim choice but never a
    /// shared prefix (each cab gets its own, in its own folder) and is saved, so the cab's Linux settings show it.
    /// Windows and a cab with its own profile are untouched. Null = nothing to inherit.
    /// </summary>
    internal LinuxRunner? ProfileFor(GameFolderEntry g, IReadOnlyList<CabLaunchProfile> profiles, IReadOnlyList<GameFolderEntry> all)
    {
        var own = profiles.FirstOrDefault(p => p.Name == g.Name)?.Linux;
        if (own is not null || OperatingSystem.IsWindows()) return own;
        var from = InheritableFrom(g, profiles, all);
        if (from is null) return null;
        var copy = CloneRunner(from);
        try { SaveProfile(new CabLaunchProfile { Name = g.Name, Linux = copy }); } catch (GameFolderException) { }
        return copy;
    }

    private static LinuxRunner? InheritableFrom(GameFolderEntry g, IReadOnlyList<CabLaunchProfile> profiles, IReadOnlyList<GameFolderEntry> all)
    {
        LinuxRunner? Of(GameFolderEntry e) => e.Id == g.Id ? null : profiles.FirstOrDefault(p => p.Name == e.Name)?.Linux;
        try
        {
            var data = new DirectoryInfo(Path.Combine(g.Path, "data")).LinkTarget;
            if (!string.IsNullOrEmpty(data))
            {
                var full = Path.IsPathRooted(data) ? data : Path.GetFullPath(Path.Combine(g.Path, data));
                var main = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
                if (main is not null && all.FirstOrDefault(e => e.Id != g.Id && CabRunningCheck.SameFolder(e.Path, main)) is { } m && Of(m) is { } viaLink) return viaLink;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var others = all.Select(Of).OfType<LinuxRunner>().GroupBy(r => (r.Kind, r.RunnerPath, r.SteamClientPath)).ToList();
        return others.Count == 1 ? others[0].First() : null;
    }

    /// <summary>A runner profile for another cab: same runner, environment (including AMD WINEDLLOVERRIDES), GameMode and Gamescope, its own prefix.</summary>
    public static LinuxRunner CloneRunner(LinuxRunner r) => new()
    {
        Kind = r.Kind, RunnerPath = r.RunnerPath, SteamClientPath = r.SteamClientPath, PrefixPath = null,
        Env = new Dictionary<string, string>(r.Env), ReuseShim = r.ReuseShim,
        GameMode = r.GameMode, Gamescope = r.Gamescope?.Clone(), ExtraDllOverrides = r.ExtraDllOverrides,
    };

    /// <summary>[2026-11-28] A cab just made from <paramref name="mainName"/> (linked cab maker) gets the main cab's Linux runner now, not at its first start.</summary>
    public void InheritProfile(string newName, string mainName)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var all = Profiles();
            if (all.Any(p => p.Name == newName && p.Linux is not null)) return;
            if (all.FirstOrDefault(p => p.Name == mainName)?.Linux is { } from)
                SaveProfile(new CabLaunchProfile { Name = newName, Linux = CloneRunner(from) });
        }
        catch (GameFolderException) { }
    }

    /// <param name="ready">Card server up and LM/relay ready, or throws with a message for the page.</param>
    public const string GamePadOffWarning = "Started, but its test menu has Gamepad (useGamePad) off, so pads do nothing in game. Turn it on in Controls or the test menu (Game settings → Gamepad).";

    public async Task<IReadOnlyList<CabLaunchReceipt>> StartAsync(IReadOnlyList<string> names, Func<CancellationToken, Task> ready, TimeSpan between, CancellationToken ct = default)
    {
        var wanted = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count is 0) throw new GameFolderException("Pick at least one cab.");
        if (wanted.Count > MaxCabs) throw new GameFolderException($"Up to {MaxCabs} cabs at once.");
        if (between < TimeSpan.Zero || between > TimeSpan.FromSeconds(60)) throw new GameFolderException("The delay between cabs is 0–60 seconds.");
        if (!await _gate.WaitAsync(0, ct)) throw new GameFolderException("Cabs are already being started.");
        List<CabLaunchReceipt>? receipts = null;
        try
        {
            var all = _games.List();
            var chosen = wanted.Select(n => all.FirstOrDefault(g => g.Id == n) ?? all.FirstOrDefault(g => g.Name == n) ?? throw new GameFolderException($"No game folder named {n}.")).ToList();
            var profiles = Profiles();
            foreach (var g in chosen)
            {
                if (!File.Exists(ExeIn(g.Path))) throw new GameFolderException($"{g.Name}: {ExactExeRunningCheck.CabExe} isn't in that folder.");
                if (new FileInfo(ExeIn(g.Path)).LinkTarget is not null || new DirectoryInfo(g.Path).LinkTarget is not null)
                    throw new GameFolderException("Linked game executables or folders cannot be launched; use the real folder.");
            }
            var dupes = chosen.GroupBy(g => Norm(g.Path)).FirstOrDefault(x => x.Count() > 1);
            if (dupes is not null) throw new GameFolderException("Two entries point at the same folder; each cab needs its own game folder.");

            foreach (var g in chosen) { try { OnCabStart?.Invoke(g); } catch (Exception) { } }
            // Start order: card server (this process) → LM/relay → cabs.
            await ready(ct);
            receipts = new List<CabLaunchReceipt>();
            var first = true;
            foreach (var g in chosen)
            {
                ct.ThrowIfCancellationRequested();
                var exe = ExeIn(g.Path);
                if (_running.Running(exe) is { } why) { receipts.Add(new(g.Name, false, "Not started: " + why + ".")); continue; }
                if (Recent(exe)) { receipts.Add(new(g.Name, false, "Not started: it was started a moment ago.")); continue; }
                if (Installer is { } inst && inst.HasShipped && !inst.FolderIsRunning(g.Path))
                {
                    try { inst.AutoInstall(g.Path, trust: Hooks); }
                    catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
                    { receipts.Add(new(g.Name, false, "Not started: " + ex.Message)); continue; }
                }
                // [2026-12-14] the check before a cab starts: netcode settings that differ from the defaults are put back; when that can't run
                // (a program from the game folder is still running, or the file is locked) the player is told in one plain line
                string? netcodeWarn = null;
                if (Installer is { } netInst)
                {
                    var nc = netInst.CheckNetcodeBeforeStart(g.Path);
                    if (nc.State == HookDllSettings.NetcodeStartState.CouldNotReset) netcodeWarn = nc.Message;
                }
                // [2026-12-15] the dev menu input latency goes back to the standard value too (backed up first); when it can't, the cab plays offline
                try
                {
                    var (lockOk, lockLine) = _games.InputDelayLockOff(g.Id);
                    if (!lockOk && lockLine is { Length: > 0 } && netcodeWarn is null)
                        netcodeWarn = lockLine + " This cab plays offline until it matches.";
                    var (kdOk, kdLine) = _games.KeyDelayToDefault(g.Id);
                    if (!kdOk && kdLine is { Length: > 0 } && netcodeWarn is null) netcodeWarn = kdLine + " This cab plays offline until it matches.";
                }
                catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
                var requireOfficial = OfficialHookRequiredFor?.Invoke(g.Name) == true || OfficialHookRequiredFor?.Invoke(g.Id) == true;
                // [2026-12-06 integrity gate] the game exe, hook DLL and bngrw.dll never stop a cab from starting: a cab that fails the check
                // plays local matches only, because the card server gives it no online matchmaker (CabIntegrityGate). Play says so.
                var hook = Hooks.Evaluate(g.Path, requireOfficial: false, forLaunch: true);
                var hookWarn = hook.Kind == HookTrust.Kind.Warn ? hook.Message : null;
                var reader = CardReaders.Evaluate(g.Path, requireSupported: false, forLaunch: true);
                if (reader.Kind == CardReaderTrust.Kind.Warn && hookWarn is null) hookWarn = reader.Message;
                var gameExe = GameExes.Evaluate(g.Path, requireOfficial: false, forLaunch: true);
                if (gameExe.Kind == GameExeTrust.Kind.Warn && hookWarn is null) hookWarn = gameExe.Message;
                var verdict = new CabIntegrity(GameExes, Hooks, CardReaders).Evaluate(g.Path);
                if (!verdict.Ok && (hookWarn is null || hookWarn == CardReaderTrust.WarnTestOverride || hookWarn == GameExeTrust.WarnTestOverride)) hookWarn = LocalPlayOnly + verdict.RowLine;   // the three warnings above name the file and its hash; this covers a missing or unreadable one
                if (requireOfficial && OutdatedNote?.Invoke() is { Length: > 0 } outdatedNote && (hookWarn is null || hookWarn == CardReaderTrust.WarnTestOverride || hookWarn == GameExeTrust.WarnTestOverride)) hookWarn = LocalPlayOnly + outdatedNote;
                if (BanNote?.Invoke() is { Length: > 0 } banNote && (hookWarn is null || hookWarn == CardReaderTrust.WarnTestOverride || hookWarn == GameExeTrust.WarnTestOverride)) hookWarn = LocalPlayOnly + banNote;
                if (requireOfficial && OfficialLmExePath?.Invoke() is { Length: > 0 } lmExe && File.Exists(lmExe)
                    && GameExes.EvaluateLm(lmExe, requireOfficial: true, forLaunch: true) is { Kind: GameExeTrust.Kind.Block } lmEv)
                { receipts.Add(new(g.Name, false, lmEv.Message ?? GameExeTrust.LaunchLmModified)); continue; }
                if (!first && between > TimeSpan.Zero) await _delay(between, ct);
                await ready(ct);
                if (_running.Running(exe) is not null || Recent(exe)) { receipts.Add(new(g.Name, false, "Not started: already running or starting.")); continue; }
                string? displayNote = null;
                try { displayNote = _games.RestoreForcedDisplay(g.Id); }
                catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { displayNote = null; }
                string? netNote = null;
                try { netNote = _games.EnsureNetworkConfig(g.Id); }
                catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
                { receipts.Add(new(g.Name, false, "Didn't start: " + ex.Message)); continue; }
                var linux = ProfileFor(g, profiles, all);
                CabLaunch.PrefixPrepare prefix = new(null, null);
                try
                {
                    if (_checkRunner) CabLaunch.CheckRunnerAvailable(linux);
                    prefix = CabLaunch.PreparePrefix(g.Path, linux); CabLaunch.EnsureGameDriveMappings(g.Path, linux);
                }
                catch (GameFolderException ex) { receipts.Add(new(g.Name, false, "Didn't start: " + ex.Message)); continue; }
                var shim = OperatingSystem.IsWindows() || linux?.ReuseShim == false ? null : _shim();
                LinuxGlobal? global = null;
                if (!OperatingSystem.IsWindows())
                    try { global = Global(); } catch (GameFolderException ex) { receipts.Add(new(g.Name, false, "Didn't start: " + ex.Message)); continue; }
                string? handoff = null;
                try { handoff = CardHandoffFor?.Invoke(g); } catch (Exception) { handoff = null; }   // no handoff: the cab uses its card.ini
                var extra = handoff is null ? null : new Dictionary<string, string> { [CardHandoff.EnvVar] = handoff };
                var plan = CabLaunch.Compose(g.Path, ExactExeRunningCheck.CabExe, linux, global, reuseShim: shim, which: _which, tile: TileFor(g.Id, chosen.Select(c => c.Id).ToList()), extraEnv: extra, hidraw: HidrawPads);
                var psi = plan.Psi;
                var handoffUsed = false;
                try
                {
                    var wait = OperatingSystem.IsWindows() ? TimeSpan.Zero : EarlyExitWait;
                    var started = _start(psi, wait);
                    if (started.ExitedEarly)
                    {
                        receipts.Add(new(g.Name, false, EarlyExitMessage(started.ExitCode, started.Output)));
                        continue;
                    }
                    handoffUsed = true;
                    lock (_recent) _recent[Norm(exe)] = _now();
                    int? pad = null;
                    try { pad = _games.State(g.Name).UseGamePad; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
                    // [2026-11-20 item 10] a pad does nothing while the test menu's Gamepad setting is off
                    var missingShim = shim is null && !OperatingSystem.IsWindows() && linux?.ReuseShim != false && (linux?.Kind ?? RunnerKind.Wine) != RunnerKind.Native;
                    var msg = hookWarn ?? (missingShim ? ReuseShim.Missing : pad == 0 ? GamePadOffWarning : "Started.");
                    if (hookWarn is not null && missingShim) msg += " " + ReuseShim.Missing;
                    else if (hookWarn is not null && pad == 0) msg += " " + GamePadOffWarning;
                    if (prefix.Note is { Length: > 0 } pn) msg += " " + pn;   // [2026-11-28] a copied prefix that lost its links was moved aside
                    if (plan.Notes.Count > 0) msg += " " + string.Join(" ", plan.Notes);   // [2026-11-28] a GameMode / gamescope that isn't installed
                    if (displayNote is { Length: > 0 }) msg += " " + displayNote;
                    if (netNote is { Length: > 0 }) msg += " " + netNote;
                    if (netcodeWarn is { Length: > 0 }) msg += " " + netcodeWarn;
                    receipts.Add(new(g.Name, true, msg));
                    first = false;
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or GameFolderException)
                {
                    receipts.Add(new(g.Name, false, "Didn't start: " + ex.Message));
                }
                finally
                {
                    if (handoff is not null && !handoffUsed) { try { HandoffUnused?.Invoke(handoff); } catch (Exception) { } }
                }
            }
            return receipts;
        }
        finally
        {
            _gate.Release();
            if (receipts is not null && receipts.Any(r => r.Started))
                try { Launched?.Invoke(receipts); } catch (Exception) { }   // a listener can't break a start
        }
    }
}

public static class ParityJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
}
