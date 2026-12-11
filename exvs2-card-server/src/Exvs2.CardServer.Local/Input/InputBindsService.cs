using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;

namespace Exvs2.CardServer.Local.Input;

/// <summary>What the page wants in one section. Null = leave as is. Binds: action → comma-separated keys or button numbers.</summary>
public sealed class BindSectionEdit
{
    public bool? Enabled { get; set; }
    public Dictionary<string, string>? Binds { get; set; }
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public string? Mode { get; set; }
    /// <summary>[2026-12-07 identical pads] The device path of the one pad this section follows (<c>Path=</c>): the game picks a pad
    /// whose path equals it. Null = leave as is, "" = remove the line. The page never sees a path: it sends <see cref="PadKey"/>
    /// and the server fills this in.</summary>
    public string? Path { get; set; }
    /// <summary>The pad the page picked for this section (its key in the pad list). The server turns it into <see cref="Path"/>
    /// (identical pads) or clears the path (any other pad). Not read by the preview itself.</summary>
    public string? PadKey { get; set; }
    /// <summary>[2026-11-20 item 15] Must be true to take a section off XInput (Mode xinput-native → blank/directinput).
    /// Without it the Mode line is kept and the preview says so (a Controls save at 11:38 dropped cab 2's XInput mode).</summary>
    public bool ModeChangeConfirmed { get; set; }
}

public sealed class BindsEdit
{
    public Dictionary<string, BindSectionEdit>? Sections { get; set; }
    public bool? XInputEmulated { get; set; }
    /// <summary>Also update the matching SnowLauncher.ini sections, so SnowLauncher doesn't write the old binds back.</summary>
    public bool AlsoSnowLauncher { get; set; } = true;
    /// <summary>[2026-11-20 item 15] The pad picker: refuse a pad another cab folder's enabled controller section already uses.</summary>
    public bool ExclusivePad { get; set; }
    /// <summary>[2026-12-04] Folders to turn off (keyboard only) so this cab can take their pad. Previewed and saved with this cab's binds.</summary>
    public List<string>? TakePadFrom { get; set; }
    /// <summary>Comment out Mode, Name and leftover ButtonA–ButtonR3 lines on every disabled controller section. Those leftover lines can stop the keyboard working.</summary>
    public bool FixDisabledControllers { get; set; }
}

public sealed record BindSectionState(
    string Id, string File, string Section, string Label, BindKind Kind, bool FilePresent, bool Present, string? Enabled,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Binds, IReadOnlyList<string> NotUnderstood,
    string? DeviceId, string? DeviceName, string? Mode, IReadOnlyList<string> OtherKeys, bool SnowPresent)
{
    /// <summary>True when this controller section is off but still has an active Mode line. That can stop the keyboard working.</summary>
    public bool DisabledModePresent { get; init; }
    /// <summary>The <c>Path=</c> line of a controller section. Never sent to a page (<see cref="HasPath"/> says whether there is one).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Path { get; init; }
    public bool HasPath => !string.IsNullOrWhiteSpace(Path);
}

public sealed record BindsFolderState(string Name, string Path, bool Exists, string? Running, bool CanUndo, bool HasSnowLauncher, string? XInputEmulated,
    IReadOnlyList<BindSectionState> Sections)
{
    /// <summary>The game folder's stable id (the name is a renamable label).</summary>
    public string Id { get; init; } = "";
    /// <summary>[2026-12-09] The cab's seat number (TERMINAL No.), for the cab picker label; null when not set.</summary>
    public int? Seat { get; init; }
    /// <summary>True when every cab controller section in config.ini is off, so this cab is keyboard-only.</summary>
    public bool KeyboardOnly { get; init; }
    /// <summary>[2026-11-20 item 10] The test menu's Gamepad setting (testmode_pcb.json useGamePad): 0 = the game ignores pads.</summary>
    public int? UseGamePad { get; init; }
    /// <summary>When true, one keyboard key listed under several actions is allowed and previewed as info, not a warning.</summary>
    public bool AllowSharedKeyboardKeys { get; init; }
}

/// <summary>
/// Keyboard / controller binds of the game folders on this PC (docs/INPUT-BINDS.md). Same rules as the Game folders
/// editor: preview → confirm exactly that preview (refused if the files changed since) → undo; only while that cab is
/// closed (exact folder, so V29 never blocks V29_P2); every file backed up first, written through a temp file, read back.
/// Only binding keys are read or written; nothing else in those files (serials, tokens, addresses) is shown or changed.
/// </summary>
public sealed class InputBindsService
{
    public const string BackupTag = ".bak-binds-";
    public const int KeepBackups = 20;

    private readonly GameFolderService _games;
    private readonly ICabRunningCheck _running;
    private readonly LogFeed? _log;
    private readonly Func<DateTime> _now;
    private readonly string _historyFile;
    private readonly string _optionsFile;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private int _busy;

    private sealed record FileWrite(string Path, byte[] Before, byte[] After);
    private sealed record Pending(string Folder, string Fingerprint, List<FileWrite> Writes, DateTime Created, IReadOnlyList<(string Folder, string Fingerprint)>? Extra = null);
    private sealed class SaveRecord { public string Folder { get; set; } = ""; public DateTime At { get; set; } public List<string[]> Files { get; set; } = new(); }

    public InputBindsService(string dataDir, GameFolderService games, ICabRunningCheck? running = null, LogFeed? log = null, Func<DateTime>? now = null)
    {
        Directory.CreateDirectory(dataDir);
        _historyFile = Path.Combine(dataDir, "inputbinds-saves.json");
        _optionsFile = Path.Combine(dataDir, "inputbinds-options.json");
        _games = games;
        _running = running ?? new CabRunningCheck();
        _log = log;
        _now = now ?? (() => DateTime.Now);
    }

    public bool Busy => Volatile.Read(ref _busy) > 0;

    /// <summary>Optional catalog of timestamped hook and config copies under exvs2-backups/.</summary>
    public Exvs2.CardServer.Local.GameFiles.FolderBackups? Catalog { get; set; }

    private static byte[]? Read(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
    private static string[] Files(string folder) => new[] { GameFolderService.ConfigIni, GameFolderService.LmIni, InputBindLayout.SnowIni }.Select(f => Path.Combine(folder, f)).ToArray();

    // ---------------- reading ----------------

    public IReadOnlyList<BindsFolderState> All() => _games.List().Select(f => State(f.Name)).ToList();

    public BindsFolderState State(string name)
    {
        var e = _games.Find(name);
        var docs = new Dictionary<string, IniText?>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in new[] { GameFolderService.ConfigIni, GameFolderService.LmIni, InputBindLayout.SnowIni })
            docs[f] = Read(Path.Combine(e.Path, f)) is { } b ? IniText.Parse(b) : null;
        var snow = docs[InputBindLayout.SnowIni];
        var sections = InputBindLayout.Sections.Select(s => SectionState(s, docs[s.File], snow)).ToList();
        var cabPads = sections.Where(x => x.Kind == BindKind.Controller && x.File == GameFolderService.ConfigIni).ToList();
        var keyboardOnly = cabPads.Count == 0 || cabPads.All(x => !string.Equals(x.Enabled, "true", StringComparison.OrdinalIgnoreCase));
        return new BindsFolderState(e.Name, e.Path, Directory.Exists(e.Path), _running.RunningIn(e.Path), LastSave(e.Path) is not null, snow is not null,
            docs[GameFolderService.ConfigIni]?.Get("xinput", "EmulatedXInputEnabled"), sections)
        { Id = e.Id, Seat = GameFolderService.ReadSeat(e.Path), UseGamePad = UseGamePadOf(e.Path), AllowSharedKeyboardKeys = AllowSharedKeyboardKeys(e), KeyboardOnly = keyboardOnly };
    }

    private static int? UseGamePadOf(string folder)
    {
        try
        {
            var p = Path.Combine(folder, "29", "testmode_pcb.json");
            if (!File.Exists(p) || !TestModeFile.TryParse(File.ReadAllBytes(p), out var tm, out _)) return null;
            return tm!.Ints.TryGetValue(TestModeFile.UseGamePadKey, out var v) ? (int)v.Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static BindSectionState SectionState(BindSectionInfo s, IniText? doc, IniText? snow)
    {
        var hook = InputBindLayout.HookKeys(s.Kind).ToDictionary(k => k, k => InputBindLayout.Split(doc?.Get(s.Section, k), s.Kind));
        var bad = hook.Values.SelectMany(v => v).Where(t => InputBindLayout.Canonical(t, s.Kind) is null).Distinct().ToList();
        var derived = InputBindLayout.Derive(hook, s.Kind);
        var known = new HashSet<string>(InputBindLayout.HookKeys(s.Kind).Append("Enabled").Concat(s.Kind == BindKind.Controller ? new[] { "DeviceId", "Name", "Path", "Mode" } : Array.Empty<string>()), StringComparer.OrdinalIgnoreCase);
        var other = doc?.Keys(s.Section).Where(k => !known.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new();
        var enabled = doc?.Get(s.Section, "Enabled");
        var mode = s.Kind == BindKind.Controller ? doc?.Get(s.Section, "Mode") : null;
        return new BindSectionState(s.Id, s.File, s.Section, s.Label, s.Kind, doc is not null, doc?.HasSection(s.Section) == true, enabled,
            derived.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value), bad,
            s.Kind == BindKind.Controller ? doc?.Get(s.Section, "DeviceId") : null,
            s.Kind == BindKind.Controller ? doc?.Get(s.Section, "Name") : null,
            mode, other, snow?.HasSection(s.SnowSection) == true)
        {
            DisabledModePresent = s.Kind == BindKind.Controller && !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(mode),
            Path = s.Kind == BindKind.Controller ? doc?.Get(s.Section, "Path") : null,
        };
    }

    // ---------------- preview ----------------

    /// <summary>What the preview shows instead of a device path (the page never shows paths).</summary>
    public const string PathShown = "(this pad's device path)";

    /// <summary>Longest Path value written: the game's file reader may cut very long lines, so a longer path isn't used.</summary>
    public const int MaxPathLength = 180;

    /// <summary>Device number "Keyboard only" writes: a DirectInput joystick number no PC has, so no pad moves this cab.</summary>
    public const string KeyboardOnlyDeviceId = "15";

    /// <summary>[2026-11-20 item 15] The pad picker never lets two cabs share a pad: the same XInput slot or DirectInput
    /// number in another folder's enabled controller section is refused (all devices / keyboard only never count).</summary>
    static string OwnerFolder(string path, string primary, IReadOnlyList<(string Folder, string Fingerprint)>? extra)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        if (string.Equals(dir, primary, StringComparison.OrdinalIgnoreCase)) return primary;
        if (extra is not null)
            foreach (var (folder, _) in extra)
                if (string.Equals(dir, folder, StringComparison.OrdinalIgnoreCase)) return folder;
        return primary;
    }

    /// <summary>Turn off the claimed pad on other cabs so this cab can use it. Rows are labelled with the other cab's name.</summary>
    List<(string Folder, string Fingerprint)> TakePadFromOthers(GameFolderEntry e, BindsEdit edit, List<ChangeRow> rows, List<string> notes, List<FileWrite> writes)
    {
        var extra = new List<(string Folder, string Fingerprint)>();
        if (edit.TakePadFrom is not { Count: > 0 } names) return extra;
        static bool Xi(string? m) => string.Equals((m ?? "").Trim(), "xinput-native", StringComparison.OrdinalIgnoreCase);
        var claimed = new List<(bool Xi, string Did)>();
        var claimedPaths = new List<string>();
        foreach (var (id, se) in edit.Sections ?? new())
        {
            var s = InputBindLayout.Sections.FirstOrDefault(x => x.Id == id);
            if (s is null || s.Kind != BindKind.Controller) continue;
            if (se.Enabled == false) continue;
            if (!string.IsNullOrWhiteSpace(se.Path)) { claimedPaths.Add(se.Path.Trim()); continue; }
            var did = (se.DeviceId ?? "").Trim();
            if (did is "" or "16" or KeyboardOnlyDeviceId) continue;
            claimed.Add((Xi(se.Mode), did));
        }
        if (claimed.Count == 0 && claimedPaths.Count == 0) return extra;
        var stamp = _now().ToString("yyyyMMdd-HHmmss");
        foreach (var raw in names)
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0) continue;
            GameFolderEntry other;
            try { other = _games.Find(name); }
            catch (GameFolderException) { throw new GameFolderException($"Can't move the pad: there's no cab named \"{name}\"."); }
            if (string.Equals(other.Path, e.Path, StringComparison.OrdinalIgnoreCase)) continue;
            var cfg = Path.Combine(other.Path, GameFolderService.ConfigIni);
            var before = Read(cfg);
            if (before is null) { notes.Add($"{other.Name}: config.ini not found, so its pad was not turned off."); continue; }
            var doc = IniText.Parse(before);
            var changed = false;
            foreach (var s in InputBindLayout.Sections.Where(x => x.Kind == BindKind.Controller && x.File == GameFolderService.ConfigIni))
            {
                if (!string.Equals(doc.Get(s.Section, "Enabled"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                var did = (doc.Get(s.Section, "DeviceId") ?? "").Trim();
                var otherPath = (doc.Get(s.Section, "Path") ?? "").Trim();
                var byPath = otherPath.Length > 0 && claimedPaths.Any(c => string.Equals(c, otherPath, StringComparison.OrdinalIgnoreCase));
                if (!byPath && !(otherPath.Length == 0 && claimed.Any(c => c.Did == did && c.Xi == Xi(doc.Get(s.Section, "Mode"))))) continue;
                var file = other.Name + " / " + s.File;
                if (doc.Set(s.Section, "Enabled", "False"))
                {
                    rows.Add(new ChangeRow(file, $"[{s.Section}] Enabled", "True", "False"));
                    changed = true;
                }
                foreach (var key in new[] { "Mode", "Name", "Path" })
                {
                    while (doc.Get(s.Section, key) is { } oldVal)
                    {
                        if (doc.CommentOut(s.Section, key, stamp) is not { } line) break;
                        rows.Add(new ChangeRow(file, $"[{s.Section}] {key}", key == "Path" ? PathShown : oldVal, key == "Path" ? PathShown : line));
                        changed = true;
                    }
                }
            }
            if (!changed) continue;
            var after = doc.ToBytes();
            if (after.AsSpan().SequenceEqual(before)) continue;
            writes.Add(new FileWrite(cfg, before, after));
            extra.Add((other.Path, Fingerprint(other.Path)));
            var running = _running.RunningIn(other.Path);
            notes.Add(running is null
                ? $"{other.Name}'s controller is turned off so this cab can use the pad."
                : $"{other.Name}'s controller is turned off so this cab can use the pad. That cab is running: it applies after the cab restarts.");
        }
        return extra;
    }

    private void RefuseSharedPad(GameFolderEntry e, BindsEdit edit, Dictionary<string, IniText?> docs)
    {
        static bool Xi(string? m) => string.Equals((m ?? "").Trim(), "xinput-native", StringComparison.OrdinalIgnoreCase);
        var taking = new HashSet<string>(edit.TakePadFrom ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, se) in edit.Sections ?? new())
        {
            var s = InputBindLayout.Sections.FirstOrDefault(x => x.Id == id);
            if (s is null || s.Kind != BindKind.Controller) continue;
            if (!string.IsNullOrWhiteSpace(se.Path))
            {
                var want = se.Path.Trim();
                foreach (var other in _games.List().Where(f => !string.Equals(f.Path, e.Path, StringComparison.OrdinalIgnoreCase) && !taking.Contains(f.Name)))
                {
                    BindsFolderState st;
                    try { st = State(other.Name); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { continue; }
                    foreach (var os in st.Sections.Where(x => x.Kind == BindKind.Controller && x.File == GameFolderService.ConfigIni && string.Equals(x.Enabled, "true", StringComparison.OrdinalIgnoreCase)))
                        if (string.Equals((os.Path ?? "").Trim(), want, StringComparison.OrdinalIgnoreCase))
                            throw new GameFolderException($"{other.Name} ({os.Label}) already uses this pad. Pick another pad, or give {other.Name} another pad first.");
                }
                continue;
            }
            if (se.DeviceId is not { } did) continue;
            did = did.Trim();
            if (did is "" or "16" or KeyboardOnlyDeviceId) continue;
            var doc = docs[s.File];
            var mode = se.Mode ?? doc?.Get(s.Section, "Mode");
            if (Xi(doc?.Get(s.Section, "Mode")) && !se.ModeChangeConfirmed) mode = "xinput-native";
            // [2026-12-10 two cabs] In XInput mode the game reads every Xbox-style pad and ignores DeviceId, so the same slot on
            // another cab says nothing about sharing a pad. The Controls page warns about two cabs in XInput instead.
            if (Xi(mode)) continue;
            foreach (var other in _games.List().Where(f => !string.Equals(f.Path, e.Path, StringComparison.OrdinalIgnoreCase) && !taking.Contains(f.Name)))
            {
                BindsFolderState st;
                try { st = State(other.Name); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { continue; }
                foreach (var os in st.Sections.Where(x => x.Kind == BindKind.Controller && x.File == GameFolderService.ConfigIni && string.Equals(x.Enabled, "true", StringComparison.OrdinalIgnoreCase) && !Xi(x.Mode)))
                    if ((os.DeviceId ?? "").Trim() == did && Xi(os.Mode) == Xi(mode))
                        throw new GameFolderException($"{other.Name} ({os.Label}) already uses {(Xi(mode) ? "XInput slot " : "DirectInput #")}{did}. Pick another pad, or give {other.Name} another pad first.");
            }
        }
    }

    public GameFolderPreview Preview(string name, BindsEdit edit)
    {
        var e = _games.Find(name);
        var rows = new List<ChangeRow>();
        var notes = new List<string>();
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var before = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var docs = new Dictionary<string, IniText?>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in new[] { GameFolderService.ConfigIni, GameFolderService.LmIni, InputBindLayout.SnowIni })
        {
            paths[f] = Path.Combine(e.Path, f);
            before[f] = Read(paths[f]);
            docs[f] = before[f] is { } b ? IniText.Parse(b) : null;
        }
        var snow = edit.AlsoSnowLauncher ? docs[InputBindLayout.SnowIni] : null;

        void Set(string file, string section, string key, string? value)
        {
            var doc = docs[file]!;
            var old = doc.Get(section, key);
            string Shown(string? v) => key == "Path" && !string.IsNullOrEmpty(v) ? PathShown : v ?? "";
            if (string.IsNullOrEmpty(value))
            {
                if (doc.Remove(section, key)) rows.Add(new ChangeRow(file, $"[{section}] {key}", Shown(old), "(removed)"));
                return;
            }
            if (doc.Set(section, key, value)) rows.Add(new ChangeRow(file, $"[{section}] {key}", old is null ? "(none)" : Shown(old), Shown(value)));
        }

        void CommentDisabled(string file, string section, string label, IniText d)
        {
            var stamp = _now().ToString("yyyyMMdd-HHmmss");
            var leftover = d.Keys(section).Where(k => k.StartsWith("Button", StringComparison.OrdinalIgnoreCase)
                && !InputBindLayout.HookKeys(BindKind.Controller).Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
            var had = false;
            foreach (var key in new[] { "Mode", "Name", "Path" }.Concat(leftover))
            {
                // Comment every active copy (a section can have two Name lines after a bad edit).
                while (d.Get(section, key) is { } oldVal)
                {
                    if (d.CommentOut(section, key, stamp) is not { } line) break;
                    had = true;
                    rows.Add(new ChangeRow(file, $"[{section}] {key}", key == "Path" ? PathShown : oldVal, key == "Path" ? PathShown : line));
                }
            }
            if (had)
                notes.Add($"{label} is off but still had a Mode line or leftover ButtonA–ButtonR3 lines. This can stop the keyboard working. Those lines will be commented out.");
        }

        if (edit.ExclusivePad) RefuseSharedPad(e, edit, docs);
        foreach (var (id, se) in edit.Sections ?? new())
        {
            var s = InputBindLayout.Sections.FirstOrDefault(x => x.Id == id) ?? throw new GameFolderException($"Unknown binds section '{id}'.");
            var doc = docs[s.File];
            if (doc is null) { notes.Add($"{s.File} not found; {s.Label} not written."); continue; }
            var snowHas = snow?.HasSection(s.SnowSection) == true;
            if (!doc.HasSection(s.Section) && se.Binds is { Count: > 0 }) notes.Add($"{s.File} had no [{s.Section}] section; it will be added.");

            if (se.Enabled is bool en)
            {
                Set(s.File, s.Section, "Enabled", en ? "True" : "False");
                if (snowHas) Set(InputBindLayout.SnowIni, s.SnowSection, "Enabled", en ? "True" : "False");
            }
            var willEnable = se.Enabled ?? string.Equals(doc.Get(s.Section, "Enabled"), "true", StringComparison.OrdinalIgnoreCase);
            if (s.Kind == BindKind.Controller)
            {
                if (se.DeviceId is { } did)
                {
                    did = did.Trim();
                    if (did.Length > 0 && !(int.TryParse(did, out var d) && d is >= 0 and <= 16)) throw new GameFolderException($"{s.Label}: device number is 0-15, or 16 for all devices.");
                    if (willEnable) Set(s.File, s.Section, "DeviceId", did);
                }
                if (se.Mode is { } mode)
                {
                    mode = mode.Trim();
                    var m = InputBindLayout.ControllerModes.FirstOrDefault(x => x.Equals(mode, StringComparison.OrdinalIgnoreCase)) ?? throw new GameFolderException($"{s.Label}: unknown mode '{mode}'.");
                    if (willEnable)
                    {
                        var was = (doc.Get(s.Section, "Mode") ?? "").Trim();
                        if (was.Equals("xinput-native", StringComparison.OrdinalIgnoreCase) && !m.Equals("xinput-native", StringComparison.OrdinalIgnoreCase) && !se.ModeChangeConfirmed)
                            notes.Add($"{s.Label}: Mode stays xinput-native (XInput). Taking a pad off XInput needs you to confirm it on the page, so it isn't dropped by accident.");
                        else Set(s.File, s.Section, "Mode", m);
                    }
                }
                if (se.Path is { } pth)
                {
                    pth = pth.Trim();
                    if (pth.Length > MaxPathLength || pth.Any(ch => char.IsControl(ch) || ch == ';')) throw new GameFolderException($"{s.Label}: that pad can't be written to the game's file. Pick another pad.");
                    if (willEnable)
                    {
                        Set(s.File, s.Section, "Path", pth);
                        if (pth.Length > 0 && snowHas)
                            notes.Add($"{s.Label}: SnowLauncher.ini can't hold a pad's device path. If you start this cab from SnowLauncher, it may write the old pad back.");
                    }
                }
                if (se.DeviceName is { } dn)
                {
                    dn = dn.Trim();
                    if (dn.Equals("Keyboard only", StringComparison.OrdinalIgnoreCase))
                        notes.Add($"{s.Label}: Name 'Keyboard only' is not written. For a keyboard-only cab, turn this controller section off.");
                    else if (dn.Length > 80 || dn.Any(ch => char.IsControl(ch) || ch is '=' or '[' or ']')) throw new GameFolderException($"{s.Label}: use a plain device name (up to 80 characters).");
                    else if (willEnable)
                    {
                        Set(s.File, s.Section, "Name", dn);
                        if (snowHas && dn.Length > 0) Set(InputBindLayout.SnowIni, s.SnowSection, "Name", dn);
                    }
                }
                if (!willEnable)
                    CommentDisabled(s.File, s.Section, s.Label, doc);
            }
            if (se.Binds is not { } binds) continue;

            var hook = InputBindLayout.HookKeys(s.Kind).ToDictionary(k => k, k => InputBindLayout.Split(doc.Get(s.Section, k), s.Kind));
            var actions = InputBindLayout.Derive(hook, s.Kind);
            foreach (var (act, raw) in binds)
            {
                if (!InputBindLayout.Actions(s.Kind).Contains(act)) throw new GameFolderException($"{s.Label}: '{act}' is not an action the game reads here.");
                var list = new List<string>();
                foreach (var t in (raw ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var c = InputBindLayout.Canonical(t, s.Kind) ?? throw new GameFolderException(s.Kind == BindKind.Keyboard
                        ? $"{s.Label} {InputBindLayout.Label(act)}: '{t}' is not a key the game knows (Shift, Ctrl, Alt and punctuation keys can't be used)."
                        : $"{s.Label} {InputBindLayout.Label(act)}: '{t}' is not a button number (1-{InputBindLayout.MaxButton}).");
                    if (!list.Contains(c, InputBindLayout.Cmp(s.Kind))) list.Add(c);
                }
                actions[act] = list;
            }
            foreach (var act in InputBindLayout.Actions(s.Kind))
                if (InputBindLayout.Required(s.Kind, act) && actions[act].Count == 0 && binds.ContainsKey(act))
                    throw new GameFolderException($"{s.Label} {InputBindLayout.Label(act)} needs a key: the game can stop reading the keyboard section if it's blank.");
            var allowKb = s.Kind == BindKind.Keyboard && AllowSharedKeyboardKeys(e);
            foreach (var w in InputBindLayout.Shared(actions, s.Kind, allowKb)) notes.Add($"{s.Label}: {w}.");
            foreach (var w in InputBindLayout.ComboFolds(actions, s.Kind)) notes.Add($"{s.Label}: {w}.");

            var expanded = InputBindLayout.Expand(actions, s.Kind);
            foreach (var key in InputBindLayout.HookKeys(s.Kind))
            {
                if (InputBindLayout.SameSet(expanded[key], hook[key], s.Kind)) continue;   // same keys, maybe another order: leave the line alone
                Set(s.File, s.Section, key, string.Join(",", expanded[key]));
            }
            if (snowHas)
            {
                foreach (var act in InputBindLayout.Actions(s.Kind))
                {
                    var key = InputBindLayout.SnowKey(act);
                    var cur = InputBindLayout.Split(snow!.Get(s.SnowSection, key), s.Kind);
                    if (InputBindLayout.SameSet(cur, actions[act], s.Kind)) continue;
                    if (actions[act].Count == 0 && snow.Get(s.SnowSection, key) is null) continue;
                    Set(InputBindLayout.SnowIni, s.SnowSection, key, string.Join(",", actions[act]));
                }
            }
            else if (edit.AlsoSnowLauncher && docs[InputBindLayout.SnowIni] is not null)
                notes.Add($"SnowLauncher.ini has no [{s.SnowSection}] section; only {s.File} is changed for {s.Label}.");
        }
        if (edit.FixDisabledControllers)
        {
            foreach (var s in InputBindLayout.Sections.Where(x => x.Kind == BindKind.Controller))
            {
                if (docs[s.File] is not { } d) continue;
                if (string.Equals(d.Get(s.Section, "Enabled"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                CommentDisabled(s.File, s.Section, s.Label, d);
            }
        }
        if (edit.XInputEmulated is bool xi)
        {
            if (docs[GameFolderService.ConfigIni] is null) notes.Add("config.ini not found; [xinput] not written.");
            else Set(GameFolderService.ConfigIni, "xinput", "EmulatedXInputEnabled", xi ? "True" : "False");
        }
        if (docs[InputBindLayout.SnowIni] is not null && !edit.AlsoSnowLauncher && rows.Count > 0)
            notes.Add("SnowLauncher.ini is left as it is. If you start this cab from SnowLauncher, it may write its own binds back.");

        var writes = new List<FileWrite>();
        foreach (var f in docs.Keys)
            if (docs[f] is { } d && before[f] is { } b) { var nb = d.ToBytes(); if (!nb.AsSpan().SequenceEqual(b)) writes.Add(new FileWrite(paths[f], b, nb)); }

        var extra = TakePadFromOthers(e, edit, rows, notes, writes);

        var running = _running.RunningIn(e.Path);
        if (running is not null) notes.Add("This cab is running: changes apply after the cab restarts.");
        var pid = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        foreach (var old in _pending.Where(p => _now() - p.Value.Created > TimeSpan.FromMinutes(30)).Select(p => p.Key).ToList()) _pending.TryRemove(old, out _);
        if (writes.Count > 0) _pending[pid] = new Pending(e.Path, Fingerprint(e.Path), writes, _now(), extra);
        if (rows.Count == 0) notes.Add("Nothing to change: the files already have these binds.");
        return new GameFolderPreview(writes.Count > 0 ? pid : "", e.Path, e.Name, rows, notes, running) { NoteKinds = notes.Select(NoteKind).ToList() };
    }

    private static string Fingerprint(string folder)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in Files(folder))
        {
            h.AppendData(System.Text.Encoding.UTF8.GetBytes(p + "|"));
            if (CabFileIo.ReadShared(p) is { } bytes) h.AppendData(bytes); else h.AppendData("missing"u8);
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    // ---------------- apply / undo ----------------

    public GameFolderResult Apply(string previewId)
    {
        Interlocked.Increment(ref _busy);
        try { return ApplyCore(previewId); } finally { Interlocked.Decrement(ref _busy); }
    }

    private GameFolderResult ApplyCore(string previewId)
    {
        if (string.IsNullOrEmpty(previewId) || !_pending.TryRemove(previewId, out var p)) return new(false, "That preview is gone (expired or already saved). Preview again.", Array.Empty<string>());
        lock (_gate)
        {
            var stamp = _now().ToString("yyyyMMdd-HHmmss-fff");
            var done = new List<(string Path, string Backup)>();
            try
            {
                if (Fingerprint(p.Folder) != p.Fingerprint) return new(false, "Not saved: the files changed since the preview (stale). Preview again.", Array.Empty<string>());
                foreach (var (folder, mark) in p.Extra ?? Array.Empty<(string, string)>())
                    if (Fingerprint(folder) != mark) return new(false, "Not saved: the files changed since the preview (stale). Preview again.", Array.Empty<string>());
                foreach (var w in p.Writes)
                {
                    var owner = OwnerFolder(w.Path, p.Folder, p.Extra);
                    Catalog?.Snapshot(owner, w.Path, force: false, move: false, note: "Before binds save");
                    var bak = BackupNames.Unique(w.Path + BackupTag + stamp);
                    File.Copy(w.Path, bak, overwrite: false);
                    done.Add((w.Path, bak));
                    var tmp = w.Path + ".tmp-binds";
                    File.WriteAllBytes(tmp, w.After);
                    File.Move(tmp, w.Path, true);
                    var written = CabFileIo.ReadShared(w.Path) ?? File.ReadAllBytes(w.Path);
                    if (!written.AsSpan().SequenceEqual(w.After)) throw new IOException("read-back check failed for " + Path.GetFileName(w.Path));
                }
            }
            catch (Exception ex)
            {
                foreach (var (path, bak) in done) { try { File.Copy(bak, path, true); } catch { } }
                _log?.Error("binds", $"binds save failed in {Path.GetFileName(p.Folder)} ({ex.Message}); files put back");
                if (CabFileIo.IsLock(ex))
                {
                    var file = done.LastOrDefault().Path is { } last ? Path.GetFileName(last) : "a settings file";
                    return new(false, CabFileIo.LockedMessage(file) + (done.Count > 0 ? " Every file was put back." : " Nothing was changed."), Array.Empty<string>());
                }
                return new(false, "Not saved: " + ex.Message + ". Every file was put back.", Array.Empty<string>());
            }
            foreach (var (path, _) in done) Prune(path);
            var hist = History();
            foreach (var grp in done.GroupBy(d => OwnerFolder(d.Path, p.Folder, p.Extra), StringComparer.OrdinalIgnoreCase))
                hist.Add(new SaveRecord { Folder = grp.Key, At = _now(), Files = grp.Select(d => new[] { d.Path, d.Backup }).ToList() });
            SaveHistory(hist);
            var names = done.Select(d => Path.GetFileName(d.Path)).Distinct().ToList();
            _log?.Info("binds", $"saved binds in {Path.GetFileName(p.Folder)}: {string.Join(", ", names)} (backups made)");
            var running = _running.RunningIn(p.Folder);
            return new(true, running is null
                ? "Saved. Backups were made first; Undo puts them back."
                : "Saved. The cab is running: changes apply after the cab restarts. Backups were made first; Undo puts them back.", names);
        }
    }

    public GameFolderResult Undo(string name)
    {
        Interlocked.Increment(ref _busy);
        try
        {
            var e = _games.Find(name);
            lock (_gate)
            {
                if (_running.RunningIn(e.Path) is { } why) return new(false, "Not undone: " + why + " Undo moves files and stays blocked while the cab is running.", Array.Empty<string>());
                var hist = History();
                var last = hist.LastOrDefault(h => CabRunningCheck.Norm(h.Folder) == CabRunningCheck.Norm(e.Path));
                if (last is null) return new(false, "Nothing to undo for this folder.", Array.Empty<string>());
                if (last.Files.Any(f => !File.Exists(f[1]))) return new(false, "A backup file is missing; nothing was changed.", Array.Empty<string>());
                var stamp = _now().ToString("yyyyMMdd-HHmmss-fff");
                foreach (var f in last.Files)
                {
                    if (File.Exists(f[0])) File.Copy(f[0], BackupNames.Unique(f[0] + ".bak-preundo-" + stamp), overwrite: false);
                    File.Copy(f[1], f[0], overwrite: true);
                }
                hist.Remove(last);
                SaveHistory(hist);
                var names = last.Files.Select(f => Path.GetRelativePath(e.Path, f[0])).ToList();
                _log?.Info("binds", $"undid the last binds save in {e.Name}: {string.Join(", ", names)}");
                return new(true, "Undone: the files are back to how they were before the last binds save.", names);
            }
        }
        finally { Interlocked.Decrement(ref _busy); }
    }

    // Per-cab Controls option (this program's data folder, not the game files).
    private sealed class OptionsFile { public Dictionary<string, FolderOpt> Folders { get; set; } = new(StringComparer.OrdinalIgnoreCase); }
    private sealed class FolderOpt { public bool AllowSharedKeyboardKeys { get; set; } }

    public bool AllowSharedKeyboardKeys(string name) => AllowSharedKeyboardKeys(_games.Find(name));

    public void SetAllowSharedKeyboardKeys(string name, bool on)
    {
        var e = _games.Find(name);
        lock (_gate)
        {
            var opts = LoadOptions();
            var key = string.IsNullOrEmpty(e.Id) ? e.Path : e.Id;
            // Drop stale path/name entries for this folder so a rename keeps the option.
            foreach (var stale in opts.Folders.Keys.Where(k => k == e.Path || k == e.Name || k == e.Id).ToList())
                opts.Folders.Remove(stale);
            if (on) opts.Folders[key] = new FolderOpt { AllowSharedKeyboardKeys = true };
            var tmp = _optionsFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(opts, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _optionsFile, true);
        }
        _log?.Info("binds", $"{e.Name}: allow one key for several keyboard buttons is now {(on ? "on" : "off")}");
    }

    private bool AllowSharedKeyboardKeys(GameFolderEntry e)
    {
        var opts = LoadOptions();
        foreach (var key in new[] { e.Id, e.Path, e.Name })
            if (!string.IsNullOrEmpty(key) && opts.Folders.TryGetValue(key, out var o) && o.AllowSharedKeyboardKeys) return true;
        return false;
    }

    private OptionsFile LoadOptions()
    {
        if (!File.Exists(_optionsFile)) return new();
        try { return JsonSerializer.Deserialize<OptionsFile>(File.ReadAllText(_optionsFile)) ?? new(); } catch (JsonException) { return new(); }
    }

    internal static string NoteKind(string note)
    {
        if (note.Contains(" triggers ", StringComparison.Ordinal) || note.Contains(" is stored as ", StringComparison.Ordinal)) return "info";
        if (note.Contains(" is bound to ", StringComparison.Ordinal) || note.Contains("can stop the keyboard working", StringComparison.Ordinal)) return "warn";
        return "";
    }

    private SaveRecord? LastSave(string folder) => History().LastOrDefault(h => CabRunningCheck.Norm(h.Folder) == CabRunningCheck.Norm(folder));

    private List<SaveRecord> History()
    {
        if (!File.Exists(_historyFile)) return new();
        try { return JsonSerializer.Deserialize<List<SaveRecord>>(File.ReadAllText(_historyFile)) ?? new(); } catch (JsonException) { return new(); }
    }

    private void SaveHistory(List<SaveRecord> h)
    {
        if (h.Count > 200) h = h.Skip(h.Count - 200).ToList();
        var tmp = _historyFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(h));
        File.Move(tmp, _historyFile, true);
    }

    private static void Prune(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        foreach (var b in Directory.GetFiles(dir, Path.GetFileName(path) + BackupTag + "*").OrderByDescending(f => f, StringComparer.Ordinal).Skip(KeepBackups))
        { try { File.Delete(b); } catch { } }
    }
}
