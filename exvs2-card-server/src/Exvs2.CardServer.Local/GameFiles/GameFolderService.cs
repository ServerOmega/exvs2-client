using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.Logging;

using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Local.GameFiles;

public sealed class GameFolderEntry
{
    /// <summary>[2026-11-19] Stable id (12 hex). The Name is only a display label and can be renamed; links use the id.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>[2026-11-19] Started by the main Play button. Missing in older lists = true.</summary>
    public bool LaunchWithPlay { get; set; } = true;
    /// <summary>When true, Play and this cab's start skip starting or waiting for any LM.</summary>
    public bool StartWithoutLm { get; set; }
    /// <summary>[2026-11-21] ServerBook id for this cab's matchmaking server. Null or empty = the Client's active server.</summary>
    public string? MatchServerId { get; set; }
}

/// <summary>What the page asks to change in one game folder. Null = leave as is.</summary>
public sealed class GameFolderEdit
{
    public int? Terminal { get; set; }
    public string? Server { get; set; }
    public bool ServerAlsoLm { get; set; } = true;
    public string? PcbIp { get; set; }
    public string? LmIp { get; set; }
    public bool? Windowed { get; set; }
    public bool? BorderlessWindow { get; set; }
    public string? Resolution { get; set; }
    public bool? FramerateLimit { get; set; }
    /// <summary>[config] OpeningScreenSkip: None, SkipReminder, SkipBrand or SkipAll.</summary>
    public string? OpeningScreenSkip { get; set; }
    // LM window (lmnfig.ini), independent of the cab's.
    public string? LmResolution { get; set; }
    public bool? LmWindowed { get; set; }
    public bool? LmBorderlessWindow { get; set; }
    public bool? LmFramerateLimit { get; set; }
    public string? LmOpeningScreenSkip { get; set; }
    /// <summary>Also update SnowLauncher.ini [Game_Config] keys that are already there (Server, PCB_IpAddress, LM_IpAddress,
    /// Serial, FramerateLimit, OpeningScreenSkip SkipAll → 3), so SnowLauncher doesn't write the old values back.</summary>
    public bool AlsoSnowLauncher { get; set; } = true;
    /// <summary>[2026-12-02 item 1] Also write SnowLauncher.ini Server / PCB_IpAddress / LM_IpAddress (keys already there) when
    /// they differ from config.ini / lmnfig.ini, even if this save doesn't change config.ini. A copied install often has
    /// the right lmnfig.ini but a leftover SnowLauncher address that SnowLauncher writes back.</summary>
    public bool SnowForceAddresses { get; set; }
    /// <summary>[2026-12-02 item 1] Network adapter names on this PC. When set, any network-interface name left in
    /// config.ini, lmnfig.ini or SnowLauncher.ini (a VPN or virtual adapter from the copied install) that isn't one of
    /// these is cleared. Null = leave.</summary>
    public IReadOnlyCollection<string>? ClearStaleInterfaces { get; set; }
    /// <summary>[2026-12-02 auto network] The adapter this PC's cab and LM now use. SnowLauncher.ini [Game_Config]
    /// PCB_InterfaceName / LM_InterfaceName that are already there are set to it (never added), so SnowLauncher
    /// doesn't write an adapter from another PC or network back. Null = leave.</summary>
    public string? SnowInterfaceName { get; set; }
    /// <summary>Set every *.battleMode in testmode_pcb.json to 0 (online). Never sets any other value. [2026-11-19] Off
    /// unless asked for: a save that didn't tick it must not change battle mode as a side effect.</summary>
    public bool BattleModeOnline { get; set; }
    public bool RandomizeSerial { get; set; }
    /// <summary>Only ever writes DisableSocketHook=False in lmnfig.ini.</summary>
    public bool EnableLmSocketHook { get; set; }
    public bool? KeyboardEnabled { get; set; }
    public Dictionary<string, string>? Keyboard { get; set; }
    public bool KeyboardAlsoLm { get; set; } = true;
    public Dictionary<string, string>? Controller { get; set; }
    /// <summary>[devmenu] EnableFullDevMenu in config.ini (and lmnfig.ini when <see cref="FullDevMenuAlsoLm"/>). Null = leave.</summary>
    public bool? FullDevMenu { get; set; }
    /// <summary>[2026-11-20 item 10] Turn the test menu's Gamepad setting (useGamePad) on. Null/false = leave.
    /// Kept so existing "Turn Gamepad on" calls still work; prefer <see cref="UseGamePad"/> for on or off.</summary>
    public bool? UseGamePadOn { get; set; }
    /// <summary>Set the test menu's Gamepad setting (useGamePad): true = 1 (on), false = 0 (off). Null = leave.</summary>
    public bool? UseGamePad { get; set; }
    public bool FullDevMenuAlsoLm { get; set; } = true;
    /// <summary>Dev menu options in 29/testmode_pcb.json (keyDelay, debug flags, matching IDs). Null = leave.</summary>
    public int? KeyDelay { get; set; }
    public int? DebugParam6 { get; set; }
    public int? DebugParam27 { get; set; }
    public int? WanMatchingGroupId { get; set; }
    public int? LanMatchingGroupId { get; set; }
    public int? InitWinstreakCount { get; set; }
    public int? RouteBattleStageNum { get; set; }
    /// <summary>TEST menu integers in 29/testmode_pcb.json (see <see cref="TestMenuOptions"/>). Null or missing keys = leave.</summary>
    /// <summary>[2026-12-08] VsyncOff in this cab's xinput-hook.ini (hook vso1): true = 1 (no vsync wait, lower input lag,
    /// may show tearing), false = 0. Null = leave.</summary>
    public bool? VsyncOff { get; set; }
    public Dictionary<string, int>? TestMenu { get; set; }
}

/// <summary>Current 29/testmode_pcb.json dev-option values (null when that key isn't in the file).</summary>
public sealed record DevMenuOptions(
    int? KeyDelay, int? Debug6, int? Debug27, int? WanMatchingGroupId, int? LanMatchingGroupId,
    int? InitWinstreakCount, int? RouteBattleStageNum);

public sealed record ChangeRow(string File, string Setting, string Before, string After);
public sealed record GameFolderPreview(string Id, string Folder, string Name, IReadOnlyList<ChangeRow> Rows, IReadOnlyList<string> Notes, string? Running)
{
    /// <summary>"info" or "warn" per Notes entry; blank or missing = default (muted). Used by the Controls preview.</summary>
    public IReadOnlyList<string>? NoteKinds { get; init; }
}
public sealed record GameFolderResult(bool Ok, string Message, IReadOnlyList<string> Files);

/// <summary>Read-out of a folder for the page. Never the serial value or card.ini.</summary>
public sealed record GameFolderState(
    string Name, string Path, bool Exists, bool LooksLikeGame, bool HasConfigIni, bool HasLmIni, bool HasTestMode, string? TestModeProblem,
    int? Terminal, string? Server, string? LmServer, string? PcbIp, string? LmIp, bool SerialSet,
    string? Windowed, string? BorderlessWindow, string? Resolution, string? FramerateLimit,
    int BattleModeCount, int BattleModeNotOnline, string? KeyboardEnabled, IReadOnlyDictionary<string, string?> Keyboard,
    IReadOnlyDictionary<string, string?> Controller, string? Running, bool CanUndo,
    bool FullDevMenu = false, bool? DllSupportsDevMenu = null)
{
    public string Id { get; init; } = "";
    public string? OpeningScreenSkip { get; init; }
    public string? LmResolution { get; init; }
    public string? LmWindowed { get; init; }
    public string? LmBorderlessWindow { get; init; }
    public string? LmFramerateLimit { get; init; }
    public string? LmOpeningScreenSkip { get; init; }
    public bool HasSnowLauncher { get; init; }
    /// <summary>SnowLauncher.ini [Game_Config] LM_IpAddress (only compared with lmnfig.ini when the real LM is used).</summary>
    public string? SnowLmIp { get; init; }
    /// <summary>[2026-11-19] The folder has a card.ini. Values are never returned; only a classification is.</summary>
    public bool HasCard { get; init; }
    /// <summary>[2026-11-30] missing, invalid, knownDefault, or unique. Never the card values.</summary>
    public string? CardKind { get; init; }
    /// <summary>[2026-11-30] One-line reason for the classification (no card values).</summary>
    public string? CardReason { get; init; }
    /// <summary>Kept for older pages: always false. Client cards no longer replace card.ini.</summary>
    public bool OfferReplace { get; init; }
    /// <summary>[2026-11-30] This cab has a Client-owned card in Client storage.</summary>
    public bool HasClientCard { get; init; }
    /// <summary>[2026-11-30] Masked Client card id, or null.</summary>
    public string? ClientCardMasked { get; init; }
    /// <summary>[2026-11-30] When true, this Client remaps the cab's login to the Client card.</summary>
    public bool UseClientCard { get; init; }
    /// <summary>[2026-11-30] Local stats were already copied from the folder card onto the Client card.</summary>
    public bool ClientCardLinked { get; init; }
    /// <summary>[2026-11-30] The folder card has a row on this Client, so the owner can copy local progress.</summary>
    public bool OfferCopyStats { get; init; }
    /// <summary>[2026-11-19] Started by the main Play button.</summary>
    public bool LaunchWithPlay { get; init; } = true;
    /// <summary>This cab starts without the Client starting or requiring an LM.</summary>
    public bool StartWithoutLm { get; init; }
    /// <summary>SnowLauncher.ini [Game_Config] keys that differ from config.ini / lmnfig.ini (names only, never values).</summary>
    public IReadOnlyList<string> SnowOutOfSync { get; init; } = Array.Empty<string>();
    /// <summary>Dev menu options from 29/testmode_pcb.json, when that file is present and readable.</summary>
    public DevMenuOptions? DevOptions { get; init; }
    /// <summary>[2026-11-20 item 10] testmode_pcb.json useGamePad (1 on, 0 off = the game ignores pads), null when not there.</summary>
    public int? UseGamePad { get; init; }
    /// <summary>[2026-11-21] ServerBook id, or empty/null for the Client's active matchmaking server.</summary>
    public string? MatchServerId { get; init; }
    /// <summary>Current TEST menu values from testmode_pcb.json for keys in <see cref="TestMenuOptions"/> (missing key = not in the file).</summary>
    public IReadOnlyDictionary<string, int?>? TestMenuValues { get; init; }
    /// <summary>[2026-12-08] VsyncOff in this cab's xinput-hook.ini: true = 1 (vsync off), false = 0 or not in the file (the
    /// hook's default is off).</summary>
    public bool VsyncOff { get; init; }
    /// <summary>The folder is gone, or it is no longer a game folder (exe missing). Safe to drop from the list.</summary>
    public bool Missing => !Exists || !LooksLikeGame;
}

/// <summary>
/// Game folders on this PC (docs/spec/WEBUI.md §5, §8): preview → confirm (exactly that preview, refused when the files
/// changed since) → undo. Only while that cab is closed. Every file is backed up first, written through a temp file,
/// read back; a failed read-back puts every file of that save back. Serial / card values are never shown or logged.
/// </summary>
public sealed class GameFolderService
{
    public const string ConfigIni = "config.ini", LmIni = "lmnfig.ini";
    /// <summary>Single sidecar (<c>config.ini.bak</c>). <see cref="LegacyBackupTag"/> is the timestamped name older builds left next to the file.</summary>
    public const string BackupTag = ".bak";
    public const string LegacyBackupTag = ".bak-web-";
    private const string Hidden = "(hidden)";

    private readonly string _listFile, _historyFile;
    private readonly ICabRunningCheck _running;
    private readonly LogFeed? _log;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    private sealed record FileWrite(string Path, byte[] Before, byte[] After);
    private sealed record Pending(string Folder, string Fingerprint, List<FileWrite> Writes, DateTime Created);
    private sealed class SaveRecord { public string Folder { get; set; } = ""; public DateTime At { get; set; } public List<string[]> Files { get; set; } = new(); }

    public GameFolderService(string dataDir, ICabRunningCheck? running = null, LogFeed? log = null, Func<DateTime>? now = null)
    {
        Directory.CreateDirectory(dataDir);
        _listFile = System.IO.Path.Combine(dataDir, "gamefolders.json");
        _historyFile = System.IO.Path.Combine(dataDir, "gamefolder-saves.json");
        _running = running ?? new CabRunningCheck();
        _log = log;
        _now = now ?? (() => DateTime.Now);
        CabCards = new CabCardStore(dataDir);
        Vault = new CardVault(dataDir);
        CabCards.Vault = Vault;
        HookCard = new HookCardSetting(dataDir);
        AutoTap = new HookAutoTapSetting(dataDir);
        CabCards.CabNameFor = id => { try { return List().FirstOrDefault(f => f.Id == id)?.Name; } catch (Exception) { return null; } };
        _dataDirForCards = dataDir;
    }

    private readonly string _dataDirForCards;

    /// <summary>[2026-12-05] Card history ("Your cards"). Every card a cab used is kept here; nothing in it is deleted.</summary>
    public CardVault Vault { get; }

    /// <summary>[2026-12-05] Per cab "Use my Client card in this cab" (on by default).</summary>
    public HookCardSetting HookCard { get; }

    /// <summary>[2026-12-05] Per cab "Tap my card automatically" (off by default).</summary>
    public HookAutoTapSetting AutoTap { get; }

    /// <summary>
    /// [2026-12-05] Bring older card lists into the history and keep a read-only copy of each folder's card.ini card. Safe to
    /// run at every start (no duplicates). Never writes, renames or re-dates card.ini, saved-cards.json or the cab cards.
    /// Returns how many cards were added.
    /// </summary>
    public int KeepCardHistory()
    {
        var added = 0;
        var saved = new List<(string, CardIdentity)>();
        var file = System.IO.Path.Combine(_dataDirForCards, CardSwapper.ListFile);
        try
        {
            if (File.Exists(file))
                foreach (var s in System.Text.Json.JsonSerializer.Deserialize<List<SavedCard>>(File.ReadAllText(file), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) ?? new())
                    saved.Add((s.Label, s.Card));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var folders = List();
        var cabs = folders.Select(f => (f.Name, CabCards.Identity(f.Id), CabCards.PreviousIdentity(f.Id))).ToList();
        added += Vault.Migrate(saved, cabs);
        Vault.MergeSameCards();
        foreach (var f in folders)
        {
            try { if (Directory.Exists(f.Path) && Vault.SnapshotFolder(f.Path, f.Name)) added++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
        }
        return added;
    }

    /// <summary>[2026-11-30] Client-owned cards for these folders. Never writes card.ini.</summary>
    public CabCardStore CabCards { get; }

    /// <summary>True when this folder's card.ini identity already has a row on this Client (for the copy-stats offer).</summary>
    public Func<CardIdentity, bool>? HasLocalStats { get; set; }

    // ---------------- the list ----------------

    public IReadOnlyList<GameFolderEntry> List()
    {
        lock (_gate)
        {
            if (!File.Exists(_listFile)) return Array.Empty<GameFolderEntry>();
            List<GameFolderEntry> l;
            try { l = JsonSerializer.Deserialize<List<GameFolderEntry>>(File.ReadAllText(_listFile)) ?? new(); }
            catch (JsonException) { return Array.Empty<GameFolderEntry>(); }
            // Older lists have no ids: give each entry one once and keep it from then on.
            if (l.Any(e => !IsId(e.Id)))
            {
                foreach (var e in l.Where(e => !IsId(e.Id))) e.Id = NewId(l);
                try { SaveList(l); } catch (IOException) { }
            }
            // [2026-12-09] One cab order everywhere (main folder first, then _P2, _P3, ...), so "Cab 1" and the top row agree.
            return CabOrder.Sort(l, e => e.Path);
        }
    }

    private static bool IsId(string? id) => id is { Length: 12 } && id.All(Uri.IsHexDigit);
    private static string NewId(IEnumerable<GameFolderEntry> l)
    {
        string id;
        do id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(); while (l.Any(e => e.Id == id));
        return id;
    }

    /// <summary>Raised after a rename: (id, old name, new name). Stores keyed by the name (cab launch profiles) follow it.</summary>
    public event Action<string, string, string>? Renamed;

    private static string CleanName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new GameFolderException("Type a name.");
        if (n.Length > 40) n = n[..40].TrimEnd();
        if (n.Any(char.IsControl)) throw new GameFolderException("Use a printable folder name.");
        return n;
    }

    /// <summary>Rename the display label only. The folder on disk is never renamed or touched.</summary>
    public GameFolderEntry Rename(string idOrName, string newName)
    {
        GameFolderEntry e; string old;
        lock (_gate)
        {
            var n = CleanName(newName);
            var l = List().ToList();
            e = l.FirstOrDefault(x => x.Id == idOrName) ?? l.FirstOrDefault(x => x.Name == idOrName) ?? throw new GameFolderException("No game folder with that name.");
            old = e.Name;
            if (old == n) return e;
            if (l.Any(x => x.Id != e.Id && string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))) throw new GameFolderException("That name is already used; give this cab a different name.");
            e.Name = n;
            SaveList(l);
        }
        _log?.Info("gamefolders", $"renamed game folder '{old}' to '{e.Name}' (only the label; the folder on disk is unchanged)");
        Renamed?.Invoke(e.Id, old, e.Name);
        return e;
    }

    /// <summary>[2026-11-19] Whether the main Play button starts this cab (per folder id; saved in the list).</summary>
    public GameFolderEntry SetLaunchWithPlay(string idOrName, bool on)
    {
        GameFolderEntry e;
        lock (_gate)
        {
            var l = List().ToList();
            e = l.FirstOrDefault(x => x.Id == idOrName) ?? l.FirstOrDefault(x => x.Name == idOrName) ?? throw new GameFolderException("No game folder with that name.");
            if (e.LaunchWithPlay == on) return e;
            e.LaunchWithPlay = on;
            SaveList(l);
        }
        _log?.Info("gamefolders", $"'{e.Name}' {(on ? "starts" : "no longer starts")} with Play");
        return e;
    }

    /// <summary>Whether this cab starts without the Client starting or waiting for any LM (saved in the list).</summary>
    public GameFolderEntry SetStartWithoutLm(string idOrName, bool on)
    {
        GameFolderEntry e;
        lock (_gate)
        {
            var l = List().ToList();
            e = l.FirstOrDefault(x => x.Id == idOrName) ?? l.FirstOrDefault(x => x.Name == idOrName) ?? throw new GameFolderException("No game folder with that name.");
            if (e.StartWithoutLm == on) return e;
            e.StartWithoutLm = on;
            SaveList(l);
        }
        _log?.Info("gamefolders", $"'{e.Name}' {(on ? "starts without an LM" : "no longer starts without an LM")}");
        return e;
    }

    /// <summary>[2026-11-21] Per-cab matchmaking server (a ServerBook id, or empty for the Client's active server).</summary>
    public GameFolderEntry SetMatchServer(string idOrName, string? serverId)
    {
        serverId = string.IsNullOrWhiteSpace(serverId) ? "" : serverId.Trim();
        if (serverId.Length > 32 || (serverId.Length > 0 && !serverId.All(Uri.IsHexDigit)))
            throw new GameFolderException("That is not a server in the list.");
        GameFolderEntry e;
        lock (_gate)
        {
            var l = List().ToList();
            e = l.FirstOrDefault(x => x.Id == idOrName) ?? l.FirstOrDefault(x => x.Name == idOrName) ?? throw new GameFolderException("No game folder with that name.");
            if ((e.MatchServerId ?? "") == serverId) return e;
            e.MatchServerId = serverId.Length == 0 ? null : serverId;
            SaveList(l);
        }
        _log?.Info("gamefolders", $"'{e.Name}' matchmaking server set to {(serverId.Length == 0 ? "Client default" : serverId)}");
        return e;
    }

    /// <summary>Redacted cabinet tag for this folder's config.ini serial, or null. The raw serial is never returned or logged.</summary>
    public static string? RedactedSerial(string folder)
    {
        try
        {
            var p = System.IO.Path.Combine(folder, ConfigIni);
            if (!File.Exists(p)) return null;
            var s = IniText.Parse(File.ReadAllBytes(p)).Get("config", "serial");
            return string.IsNullOrWhiteSpace(s) ? null : Redact.Serial(s.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    /// <summary>[2026-12-05] Game PCB id prefixes for IB client cabs (and the LM). The game's card reader file builds the
    /// PCB id it sends as prefix + the 4-character config.ini serial, so the card server sees prefix + serial, never the
    /// short serial alone. A 12-character serial is sent as it is.</summary>
    public static readonly string[] GamePcbPrefixes = { "28951428", "28951128", "28951328" };

    /// <summary>[2026-12-05] Every redacted tag the game may send for this folder: the serial as written, plus each known
    /// prefix + a 4-character serial (and config.ini serialprefix + serial when set). Empty when there is no serial.</summary>
    public static IReadOnlyList<string> PcbTags(string folder)
    {
        try
        {
            var p = System.IO.Path.Combine(folder, ConfigIni);
            if (!File.Exists(p)) return Array.Empty<string>();
            var ini = IniText.Parse(File.ReadAllBytes(p));
            var s = ini.Get("config", "serial")?.Trim();
            if (string.IsNullOrEmpty(s)) return Array.Empty<string>();
            var tags = new List<string>();
            var pre = ini.Get("config", "serialprefix")?.Trim();
            if (s.Length == 4)
            {
                if (!string.IsNullOrEmpty(pre)) tags.Add(Redact.Serial(pre + s));
                foreach (var x in GamePcbPrefixes) tags.Add(Redact.Serial(x + s));
            }
            tags.Add(Redact.Serial(s));
            return tags.Distinct(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return Array.Empty<string>(); }
    }

    /// <summary>[2026-12-05] This game request's PCB tag belongs to this folder.</summary>
    public static bool IsPcbOf(string folder, string? pcb) =>
        !string.IsNullOrEmpty(pcb) && PcbTags(folder).Contains(pcb, StringComparer.OrdinalIgnoreCase);

    /// <summary>config.ini [config] IpAddress, or null when the file or key is missing. Never logs the value.</summary>
    public static string? ReadPcbIp(string folder)
    {
        try
        {
            var p = System.IO.Path.Combine(folder, ConfigIni);
            if (!File.Exists(p)) return null;
            return IniText.Parse(File.ReadAllBytes(p)).Get("config", "IpAddress");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void SaveList(List<GameFolderEntry> l)
    {
        var tmp = _listFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(l, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _listFile, true);
    }

    /// <summary>Copy gamefolders.json to gamefolders.json.bak before a replace or remove. A later change overwrites that one backup.</summary>
    private void BackupList()
    {
        if (!File.Exists(_listFile)) return;
        SidecarBackup.Atomic(SidecarBackup.PathOf(_listFile), File.ReadAllBytes(_listFile));
        var dir = System.IO.Path.GetDirectoryName(_listFile);
        if (dir is not null) SidecarBackup.CollapseDirectory(dir);
    }

    /// <summary>true = write useGamePad 1, false = write 0, null = leave. <see cref="GameFolderEdit.UseGamePad"/> wins over the older on-only flag.</summary>
    private static bool? WantUseGamePad(GameFolderEdit edit) => edit.UseGamePad ?? (edit.UseGamePadOn == true ? true : null);

    /// <summary>testmode_pcb.json useGamePad (1 on, 0 off), or null when the file or key isn't there.</summary>
    public static int? ReadUseGamePad(string folder)
    {
        try
        {
            var p = System.IO.Path.Combine(folder, "29", "testmode_pcb.json");
            if (!File.Exists(p) || !TestModeFile.TryParse(File.ReadAllBytes(p), out var tm, out _)) return null;
            return tm!.Ints.TryGetValue(TestModeFile.UseGamePadKey, out var v) ? (int)v.Value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>[2026-12-09] The cab's seat number from testmode_pcb.json (networkId + 1), or null when the file or key isn't there.</summary>
    public static int? ReadSeat(string folder)
    {
        try
        {
            var p = TestModePath(folder);
            if (!File.Exists(p) || !TestModeFile.TryParse(CabFileIo.ReadShared(p) ?? File.ReadAllBytes(p), out var tm, out _)) return null;
            return tm!.Ints.TryGetValue(TestModeFile.NetworkIdKey, out var v) ? (int)v.Value + 1 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Why this path can't be a game folder, or null.</summary>
    public static string? FolderProblem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Type the folder's full path.";
        path = path.Trim();
        if (!System.IO.Path.IsPathFullyQualified(path)) return "Use the full path (for example C:\\Games\\EXVS2IB_V29).";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return "Network folders can't be used; use a folder on this PC.";
        if (!Directory.Exists(path)) return "That folder doesn't exist on this PC.";
        var hasExe = Directory.EnumerateFiles(path, "vsac29_Release*.exe").Any();
        var hasCfg = File.Exists(System.IO.Path.Combine(path, ConfigIni)) || File.Exists(System.IO.Path.Combine(path, "29", "testmode_pcb.json"));
        return hasExe && hasCfg ? null : "This doesn't look like a game folder (it needs vsac29_Release.exe and config.ini or 29\\testmode_pcb.json).";
    }

    public GameFolderEntry Add(string path, string? name)
    {
        if (FolderProblem(path) is { } why) throw new GameFolderException(why);
        path = System.IO.Path.GetFullPath(path.Trim());
        lock (_gate)
        {
            LastAddMessage = null;
            var l = List().ToList();
            var n = CleanName(string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(path) : name);
            var samePath = l.FirstOrDefault(e => CabRunningCheck.Norm(e.Path) == CabRunningCheck.Norm(path));
            if (samePath is not null)
            {
                LastCardNote = MintClientCard(samePath);
                if (LastCardNote is not null) _log?.Info("gamefolders", $"'{samePath.Name}': {LastCardNote}");
                return samePath;
            }
            var sameName = l.FirstOrDefault(e => string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase));
            if (sameName is not null)
            {
                // Same display name, different folder: keep this cab's id, seat (in the old folder is left alone)
                // and Client card, and point the entry at the new path. The old folder on disk is not changed.
                BackupList();
                sameName.Path = path;
                SaveList(l);
                LastAddMessage = "Replaced the old " + sameName.Name + " entry with this folder.";
                LastCardNote = MintClientCard(sameName);
                if (LastCardNote is not null) _log?.Info("gamefolders", $"'{sameName.Name}': {LastCardNote}");
                if (File.Exists(System.IO.Path.Combine(path, CardIdentity.FileName)))
                    LastCardNote = LastCardNote is null ? LeftoverCardNote : LastCardNote + " " + LeftoverCardNote;
                _log?.Info("gamefolders", LastAddMessage + " The old folder on disk was not changed.");
                return sameName;
            }
            var e = new GameFolderEntry { Id = NewId(l), Name = n, Path = path };
            l.Add(e);
            SaveList(l);
            LastCardNote = MintClientCard(e);
            if (LastCardNote is not null) _log?.Info("gamefolders", $"'{n}': {LastCardNote}");
            // [2026-12-02 item 28] a card.ini copied with the folder is left alone and not used; say so in one line
            if (File.Exists(System.IO.Path.Combine(path, CardIdentity.FileName)))
                LastCardNote = LastCardNote is null ? LeftoverCardNote : LastCardNote + " " + LeftoverCardNote;
            _log?.Info("gamefolders", $"added game folder '{n}'");
            return e;
        }
    }

    /// <summary>[2026-12-02 item 28] Shown when the folder still has a card.ini (from another install). It is never written.</summary>
    public const string LeftoverCardNote = "This cab uses its own card on this Client. The card file left in this folder isn't used.";

    /// <summary>[2026-11-30] Note from the last Client-card mint, for the page. Never a secret.</summary>
    public string? LastCardNote { get; private set; }

    /// <summary>One-line note when Add replaced an existing same-name entry, or null.</summary>
    public string? LastAddMessage { get; private set; }

    /// <summary>True when another listed cab already has this card as its Client card, or the optional extra check says so.</summary>
    bool TakenCards(CardIdentity c, string? exceptId = null)
    {
        if (CabCards.Taken(c, exceptId)) return true;
        foreach (var o in List())
        {
            if (exceptId is not null && o.Id == exceptId) continue;
            // Folder files are not the live identity, but a minted card must still not collide with one.
            if (CardIdentity.ReadFolder(o.Path) is { } k && k.SameCard(c)) return true;
        }
        return false;
    }

    /// <summary>Optional name from Setup's new-card step. Applied to the first new Client card (or an existing one
    /// whose label is still a default). A typed name is treated as chosen by the player, so first-registration
    /// auto-naming will not replace it. Blank leaves the default label, which a first pilot name can replace.</summary>
    public void ApplySetupCardName(string? name)
    {
        var label = CardVault.CleanLabel(name);
        if (label.Length == 0)
        {
            CabCards.NextMintLabel = null;
            return;
        }
        var first = List().FirstOrDefault();
        if (first is not null && CabCards.Identity(first.Id) is { } have)
        {
            if (Vault.Find(have) is { } row && CardVault.IsDefaultLabel(row.Label))
            {
                Vault.Rename(row.Id, label);
                _log?.Info("gamefolders", "'" + first.Name + "': the new card was named from Setup.");
            }
            CabCards.NextMintLabel = null;
            return;
        }
        CabCards.NextMintLabel = label;
        if (first is not null && CabCards.Get(first.Id) is null)
        {
            var n = MintClientCard(first);
            if (n is not null) { _log?.Info("gamefolders", "'" + first.Name + "': " + n); LastCardNote = n; }
        }
    }

    string? MintClientCard(GameFolderEntry e, Func<CardIdentity, bool>? taken = null)
    {
        if (_running.RunningIn(e.Path) is { } why)
            return "A Client card will be made when this cab is closed. " + why;
        try { return CabCards.EnsureMinted(e.Id, c => (taken?.Invoke(c) ?? false) || TakenCards(c, e.Id)); }
        catch (GameFolderException ex) { return ex.Message; }
    }

    /// <summary>[2026-11-30] Mint a Client-owned card for every listed folder that has none, while those cabs are closed. Never writes card.ini.</summary>
    public IReadOnlyList<string> EnsureClientCards(Func<CardIdentity, bool>? taken = null)
    {
        var notes = new List<string>();
        foreach (var e in List())
        {
            var n = MintClientCard(e, taken);
            if (n is not null) { _log?.Info("gamefolders", $"'{e.Name}': {n}"); notes.Add(e.Name + ": " + n); LastCardNote = n; }
        }
        return notes;
    }

    /// <summary>Kept name: does not write card.ini. Copies local stats onto the Client card when asked.</summary>
    public SharedCardIds.ReplaceResult CopyFolderStatsToClientCard(string name, CardStore cards, ServerConfig cfg)
    {
        var e = Find(name);
        if (_running.RunningIn(e.Path) is { } why)
            return new(false, $"{e.Name}: {why}. Local progress can only be copied while this cab is closed.", null, false);
        if (CabCards.Get(e.Id) is null || CabCards.Identity(e.Id) is null)
        {
            var minted = MintClientCard(e);
            if (CabCards.Identity(e.Id) is null)
                return new(false, minted ?? "This cab has no Client card yet.", null, false);
        }
        var folder = CardIdentity.ReadFolder(e.Path);
        var copied = CabCards.CopyLocalStats(e.Id, folder, cards, cfg);
        var msg = copied
            ? "Local stats were copied to the Client card. The folder's card.ini and its public leaderboard row were left as they are."
            : "This Client had no local stats for the folder card, or the folder has no card.ini. The Client card is unchanged.";
        return new(true, msg, null, copied);
    }

    /// <summary>Turn the Client-card remap on or off for this cab (switch back to the folder card.ini without writing it).</summary>
    public void SetUseClientCard(string name, bool on)
    {
        var e = Find(name);
        // [2026-12-05] allowed while the cab runs: the change is used at its next card read
        if (CabCards.Get(e.Id) is null)
        {
            var n = MintClientCard(e);
            if (CabCards.Get(e.Id) is null) throw new GameFolderException(n ?? "This cab has no Client card yet.");
        }
        CabCards.SetUseClientCard(e.Id, on);
        try { HookCard.Apply(e, on, null); } catch (Exception) { }
        _log?.Info("gamefolders", $"'{e.Name}' will use the {(on ? "Client card" : "folder card.ini")}.");
    }

    bool OfferCopy(GameFolderEntry e)
    {
        if (CabCards.Get(e.Id)?.Linked == true) return false;
        if (CabCards.Identity(e.Id) is null) return false;
        var folder = CardIdentity.ReadFolder(e.Path);
        if (folder is null || HasLocalStats is null) return false;
        try { return HasLocalStats(folder); }
        catch (Exception) { return false; }
    }

    static (string Kind, string Reason, bool Offer) CardView(string path)
    {
        var s = SharedCardIds.InspectFolder(path);
        var kind = s.Kind switch
        {
            SharedCardIds.Kind.Missing => "missing",
            SharedCardIds.Kind.Invalid => "invalid",
            SharedCardIds.Kind.KnownDefault => "knownDefault",
            _ => "unique",
        };
        return (kind, s.Reason, s.OfferReplace);
    }

    /// <summary>[2026-11-20 item 14] Defaults for a newly added folder: the full dev menu on (config.ini, and lmnfig.ini when
    /// there is one) with debugParams #6 = 1 (connect during ALL.Net maintenance) and #27 = 1 (no error without PCB 1/2),
    /// since the dev menu stops bngrw.dll forcing those two. Uses the same preview + save as the page, so every file is
    /// backed up first and Undo puts it back. Skipped (with the reason) while the cab runs or when its bngrw.dll doesn't
    /// read the switch. Returns a line for the page.</summary>
    public string DevMenuDefaults(string name)
    {
        var e = Find(name);
        if (_running.RunningIn(e.Path) is { } why) return "Dev menu defaults not set: " + why + ". Turn them on in this folder's Dev menu settings later.";
        if (DevMenuSupport.DllKnowsKey(e.Path) != true) return "Dev menu defaults not set: this folder's bngrw.dll doesn't read EnableFullDevMenu.";
        var pv = Preview(name, new GameFolderEdit { FullDevMenu = true, DebugParam6 = 1, DebugParam27 = 1 });
        if (string.IsNullOrEmpty(pv.Id)) return "Full dev menu, #6 and #27 were already on.";
        var r = Apply(pv.Id);
        if (!r.Ok) return "Dev menu defaults not set: " + r.Message;
        _log?.Info("gamefolders", $"'{e.Name}': full dev menu on with #6=1 and #27=1 (new folder default; backups made)");
        return "Full dev menu on with #6 = 1 and #27 = 1 (files backed up first; Undo puts them back).";
    }

    /// <summary>[2026-12-15] The input latency (keyDelay) in this folder's 29/testmode_pcb.json, read only. Null when the file or the entry
    /// is missing or can't be parsed (the game then uses its own value). Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when the file is there but can't be read.</summary>
    public static int? ReadKeyDelay(string folder)
    {
        var path = TestModePath(folder);
        if (!File.Exists(path)) return null;
        var bytes = CabFileIo.ReadShared(path) ?? throw new IOException("testmode_pcb.json can't be read.");
        if (!TestModeFile.TryParse(bytes, out var tm, out _) || tm is null) return null;
        return tm.Ints.TryGetValue(DevMenuSupport.KeyDelayKey, out var v) ? (int)v.Value : null;
    }

    public static int? ReadInputDelayLock(string folder)
    {
        var path = TestModePath(folder);
        if (!File.Exists(path)) return null;
        var bytes = CabFileIo.ReadShared(path) ?? throw new IOException("testmode_pcb.json can't be read.");
        if (!TestModeFile.TryParse(bytes, out var tm, out var why) || tm is null)
            throw new IOException("Input delay lock not checked: " + why);
        return tm.Ints.TryGetValue(DevMenuSupport.InputDelayLockKey, out var value) ? (int)value.Value : null;
    }

    /// <summary>Clear debugParams[3] before launch using the checksummed, backed-up test-menu editor.
    /// A running cab keeps its in-memory settings; never rewrite its file.</summary>
    public (bool Ok, string? Line) InputDelayLockOff(string name)
    {
        var e = Find(name);
        try
        {
            var current = ReadInputDelayLock(e.Path);
            if (current is null or 0) return (true, null);
            if (_running.RunningIn(e.Path) is { } why)
                return (false, "Input delay lock wasn't turned off: " + why);
            var preview = Preview(name, new GameFolderEdit
                { TestMenu = new Dictionary<string, int> { [DevMenuSupport.InputDelayLockKey] = 0 } });
            if (!string.IsNullOrEmpty(preview.Id))
            {
                var result = Apply(preview.Id);
                if (!result.Ok) return (false, "Input delay lock wasn't turned off: " + result.Message);
            }
            if (ReadInputDelayLock(e.Path) != 0) return (false, "Input delay lock wasn't turned off: read-back did not match.");
            _log?.Info("gamefolders", $"'{e.Name}': input delay lock (debugParams[3]) turned off (backup made)");
            return (true, "Input delay lock turned off (backup made).");
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        { return (false, "Input delay lock wasn't turned off: " + ex.Message); }
    }

    /// <summary>
    /// [2026-12-15] Every Client start (and before Play starts a cab): put this folder's dev menu input latency (keyDelay in
    /// 29/testmode_pcb.json) back to <see cref="DevMenuSupport.KeyDelayDefault"/>. Uses the same preview + save as the Dev menu
    /// editor, so the file is backed up first, its SHA-1 is recalculated, and Undo puts it back. Never touches a folder whose cab is
    /// running. Returns whether the value now matches (or there is nothing to match: no file or no entry) and one line for the log.
    /// </summary>
    public (bool Ok, string? Line) KeyDelayToDefault(string name)
    {
        var e = Find(name);
        int? cur;
        try { cur = ReadKeyDelay(e.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (false, "Input latency not checked: testmode_pcb.json can't be read."); }
        if (cur is null || cur == DevMenuSupport.KeyDelayDefault) return (true, null);
        if (_running.RunningIn(e.Path) is { } why) return (false, $"Input latency is {cur} frames, not the standard {DevMenuSupport.KeyDelayDefault}, and wasn't put back: {why}.");
        try
        {
            var pv = Preview(name, new GameFolderEdit { KeyDelay = DevMenuSupport.KeyDelayDefault });
            if (string.IsNullOrEmpty(pv.Id)) return (ReadKeyDelay(e.Path) is not int k || k == DevMenuSupport.KeyDelayDefault, null);
            var r = Apply(pv.Id);
            if (!r.Ok) return (false, "Input latency not put back: " + r.Message);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { return (false, "Input latency not put back: " + ex.Message); }
        _log?.Info("gamefolders", $"'{e.Name}': input latency (keyDelay) {cur} -> {DevMenuSupport.KeyDelayDefault} frames, the standard value (backup made)");
        return (true, $"Input latency put back from {cur} to the standard {DevMenuSupport.KeyDelayDefault} frames.");
    }

    /// <summary>Turn on TEST menu Coin options → Free play (<see cref="TestMenuOptions.FreePlayKey"/>) in
    /// 29/testmode_pcb.json for a newly added folder. Uses the same preview + save as the page, so every file is
    /// backed up first and Undo puts it back. Skipped (with the reason) while the cab runs, when the file or the
    /// Free play entry is missing, or when it is already on. Returns a line for the page.</summary>
    public string FreePlayDefaults(string name)
    {
        var e = Find(name);
        if (_running.RunningIn(e.Path) is { } why) return "Free play not set: " + why + ". Turn it on in this folder's Test menu settings later.";
        var pv = Preview(name, new GameFolderEdit { TestMenu = new Dictionary<string, int> { [TestMenuOptions.FreePlayKey] = 1 } });
        if (string.IsNullOrEmpty(pv.Id))
        {
            var problem = pv.Notes.FirstOrDefault(n =>
                n.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || n.Contains("not written", StringComparison.OrdinalIgnoreCase)
                || n.StartsWith("testmode_pcb.json:", StringComparison.Ordinal));
            if (problem is not null) return "Free play not set: " + problem;
            return "Free play was already on.";
        }
        var r = Apply(pv.Id);
        if (!r.Ok) return "Free play not set: " + r.Message;
        _log?.Info("gamefolders", $"'{e.Name}': free play on (new folder default; backups made)");
        return "Free play on (files backed up first; Undo puts them back).";
    }

    /// <summary>
    /// [2026-12-06] Before a cab starts, if its config.ini has both InterfaceName and IpAddress set, comment out
    /// InterfaceName (IpAddress is left as-is) and keep a timestamped backup. Skipped while the cab is running, when
    /// the file is missing, or when only one of the two keys is set. Returns <see cref="ConfigConflictFix.Notice"/>
    /// when the file was written, otherwise null.
    /// </summary>
    public string? EnsureNetworkConfig(string name)
    {
        var e = Find(name);
        if (_running.RunningIn(e.Path) is not null) return null;
        try
        {
            var notice = ConfigConflictFix.TryFix(System.IO.Path.Combine(e.Path, ConfigIni));
            if (notice is not null) _log?.Info("gamefolders", $"'{e.Name}': {notice}");
            return notice;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GameFolderException(ConfigConflictFix.WriteFailed);
        }
    }

    /// <summary>
    /// [2026-12-06] If this cab still has the display values an earlier Client wrote (1080p borderless with the
    /// frame limit on) and a .bak-web- copy of the earlier values is in the folder, put those display keys back
    /// once. Skipped while the cab is running, when the file is missing, or after this has already run for the
    /// folder. Returns <see cref="DisplayRestore.Notice"/> when the file was written, otherwise null. Failures
    /// are logged and left as they are; they do not block a launch.
    /// </summary>
    public string? RestoreForcedDisplay(string name)
    {
        var e = Find(name);
        if (_running.RunningIn(e.Path) is not null) return null;
        try
        {
            var notice = DisplayRestore.TryRestore(e.Path, e.Id, DisplayRestoreMarkerPath(), _now());
            if (notice is not null) _log?.Info("gamefolders", $"'{e.Name}': {notice}");
            return notice;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Warn("gamefolders", $"'{e.Name}': couldn't put display settings back ({ex.GetType().Name}).");
            return null;
        }
    }

    /// <summary>
    /// [2026-12-06] Run <see cref="RestoreForcedDisplay"/> for every listed, closed cab. Safe at every Client start.
    /// </summary>
    public void RestoreForcedDisplayAll()
    {
        foreach (var e in List().Where(f => !IsMissing(f)))
        {
            try { RestoreForcedDisplay(e.Id); }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
        }
    }

    private string DisplayRestoreMarkerPath() => System.IO.Path.Combine(_dataDirForCards, DisplayRestore.MarkerName);

    /// <summary>
    /// Drop a folder from the Client list only (gamefolders.json). Never deletes, unlinks, or otherwise
    /// changes anything inside the cab directory, including data/mods junctions or symlinks.
    /// </summary>
    public void Remove(string name)
    {
        lock (_gate)
        {
            var l = List().ToList();
            var hit = l.FirstOrDefault(e => e.Id == name) ?? l.FirstOrDefault(e => e.Name == name) ?? throw new GameFolderException("No game folder with that name.");
            if (_running.RunningIn(hit.Path) is { } why)
                throw new GameFolderException("Stop " + hit.Name + " first, then remove it. " + why);
            BackupList();
            l.Remove(hit); name = hit.Name;
            SaveList(l);
            _log?.Info("gamefolders", $"removed game folder '{name}' from the list (the folder itself is untouched; data links were not removed)");
        }
    }

    /// <summary>True when the folder is gone or the game exe (or required files) are missing. Never looks at cards.</summary>
    public static bool IsMissing(GameFolderEntry e) =>
        e is null || string.IsNullOrWhiteSpace(e.Path) || !Directory.Exists(e.Path) || FolderProblem(e.Path) is not null;

    /// <summary>Drop every missing folder from the list. Does not delete files, cards, or anything on disk.</summary>
    public IReadOnlyList<GameFolderEntry> RemoveMissing()
    {
        lock (_gate)
        {
            var l = List().ToList();
            var gone = l.Where(IsMissing).ToList();
            if (gone.Count == 0) return gone;
            BackupList();
            foreach (var e in gone) l.Remove(e);
            SaveList(l);
            _log?.Info("gamefolders", $"removed {gone.Count} missing game folder{(gone.Count == 1 ? "" : "s")} from the list (folders on disk and cards were not deleted): {string.Join(", ", gone.Select(x => x.Name))}");
            return gone;
        }
    }

    /// <summary>
    /// Give every listed, closed cab a free TERMINAL No. (1-16) when its test menu file already has that entry
    /// and the cab has no valid seat. Never changes a running cab, never writes a missing test menu file, and
    /// never changes a cab that already has a valid seat (duplicates are left for Remove or an explicit Fix).
    /// Files are backed up first.
    /// </summary>
    public IReadOnlyList<string> EnsureSeats()
    {
        var notes = new List<string>();
        var listed = List().Where(e => !IsMissing(e)).ToList();
        var used = new HashSet<int>();
        var missing = new List<GameFolderEntry>();
        foreach (var e in listed)
        {
            int? seat = null;
            try { seat = GameFolderDetect.ReadFolder(e.Path, true, e.Name).Seat; } catch { }
            if (seat is >= 1 and <= 16) used.Add(seat.Value);
            else missing.Add(e);
        }
        foreach (var e in missing)
        {
            if (_running.RunningIn(e.Path) is { } why)
            {
                notes.Add(e.Name + ": seat not set: " + why);
                continue;
            }
            var next = NewCabSlots.Seats(used.Select(i => (int?)i), 1);
            if (next.Count == 0) { notes.Add("No free seat (1-16) is left."); break; }
            var seat = next[0];
            try
            {
                var pv = Preview(e.Id, new GameFolderEdit { Terminal = seat });
                if (pv.Rows.Count == 0)
                {
                    var reason = pv.Notes.FirstOrDefault();
                    if (reason is not null) notes.Add(e.Name + ": " + reason);
                    continue;
                }
                var r = Apply(pv.Id);
                if (!r.Ok) { notes.Add(e.Name + ": " + r.Message); continue; }
                used.Add(seat);
                notes.Add(e.Name + ": seat " + seat + " (files backed up first).");
            }
            catch (GameFolderException ex) { notes.Add(e.Name + ": " + ex.Message); }
        }
        return notes;
    }

    /// <summary>By stable id first, then by display name (older pages and links).</summary>
    public GameFolderEntry Find(string idOrName)
    {
        var l = List();
        return l.FirstOrDefault(e => e.Id == idOrName) ?? l.FirstOrDefault(e => e.Name == idOrName) ?? throw new GameFolderException("No game folder with that name.");
    }

    // ---------------- reading ----------------

    /// <summary>[2026-11-23] Read a cab file the running game may hold open (testmode_pcb.json, config.ini): shared read, so
    /// the game's own open handle doesn't make the Cabs page or the Client window fail with "being used by another process".</summary>
    private static byte[]? Read(string path) => CabFileIo.ReadShared(path);

    public GameFolderState State(string name)
    {
        var e = Find(name);
        var cfgB = Read(System.IO.Path.Combine(e.Path, ConfigIni));
        var lmB = Read(System.IO.Path.Combine(e.Path, LmIni));
        var tmB = Read(TestModePath(e.Path));
        var cfg = cfgB is null ? null : IniText.Parse(cfgB);
        var lm = lmB is null ? null : IniText.Parse(lmB);
        var snowB = Read(System.IO.Path.Combine(e.Path, SnowIni));
        var snow = snowB is null ? null : IniText.Parse(snowB);
        TestModeFile.Parsed? tm = null; string? tmWhy = null;
        if (tmB is not null && !TestModeFile.TryParse(tmB, out tm, out tmWhy)) tm = null;
        var battle = tm?.Ints.Where(kv => TestModeFile.IsBattleModeKey(kv.Key)).ToList() ?? new();
        int? terminal = tm is not null && tm.Ints.TryGetValue(TestModeFile.NetworkIdKey, out var nid) ? (int)nid.Value + 1 : null;
        var kb = GameOptions.KeyboardFields.ToDictionary(k => k, k => cfg?.Get("keyboard", k));
        var ctl = GameOptions.ControllerFields.ToDictionary(k => k, k => cfg?.Get("controller", k));
        var card = CardView(e.Path);
        var cc = CabCards.Get(e.Id);   // [2026-12-05 settings freeze] read once (each Get reads and parses the card list file)
        return new GameFolderState(e.Name, e.Path, Directory.Exists(e.Path), FolderProblem(e.Path) is null, cfg is not null, lm is not null, tmB is not null,
            tmB is null ? null : tmWhy, terminal, cfg?.Get("config", "Server"), lm?.Get("config", "Server"), cfg?.Get("config", "IpAddress"), lm?.Get("config", "IpAddress"),
            !string.IsNullOrEmpty(cfg?.Get("config", "serial")),
            cfg?.Get("config", "Windowed"), cfg?.Get("config", "BorderlessWindow"), cfg?.Get("display", "Resolution"), cfg?.Get("display", "FramerateLimit"),
            battle.Count, battle.Count(b => b.Value.Value != 0), cfg?.Get("keyboard", "Enabled"), kb, ctl, _running.RunningIn(e.Path), LastSave(e.Path) is not null,
            DevMenuSupport.IsOn(cfg?.Get(DevMenuSupport.Section, DevMenuSupport.Key)), DevMenuSupport.DllKnowsKey(e.Path))
        {
            Id = e.Id,
            HasCard = File.Exists(System.IO.Path.Combine(e.Path, "card.ini")),
            CardKind = card.Kind, CardReason = card.Reason, OfferReplace = false,
            HasClientCard = cc is { } ce && ce.Masked.Length > 0,
            ClientCardMasked = cc?.Masked,
            UseClientCard = cc?.UseClientCard ?? false,
            ClientCardLinked = cc?.Linked ?? false,
            OfferCopyStats = OfferCopy(e),
            LaunchWithPlay = e.LaunchWithPlay,
            StartWithoutLm = e.StartWithoutLm,
            OpeningScreenSkip = cfg?.Get("config", "OpeningScreenSkip"),
            LmResolution = lm?.Get("display", "Resolution"), LmWindowed = lm?.Get("config", "Windowed"), LmBorderlessWindow = lm?.Get("config", "BorderlessWindow"),
            LmFramerateLimit = lm?.Get("display", "FramerateLimit"), LmOpeningScreenSkip = lm?.Get("config", "OpeningScreenSkip"),
            HasSnowLauncher = snow is not null, SnowLmIp = snow?.Get("Game_Config", "LM_IpAddress"),
            SnowOutOfSync = snow is null ? Array.Empty<string>() : SnowDiff(snow, cfg, lm),
            DevOptions = tm is null ? null : ReadDevOptions(tm),
            UseGamePad = tm is not null && tm.Ints.TryGetValue(TestModeFile.UseGamePadKey, out var ugp) ? (int)ugp.Value : null,
            MatchServerId = string.IsNullOrWhiteSpace(e.MatchServerId) ? null : e.MatchServerId.Trim(),
            TestMenuValues = ReadTestMenu(tm),
            VsyncOff = ReadHookFlag(e.Path, "VsyncOff"),
        };
    }

    /// <summary>[2026-12-08] One on/off key from a cab's xinput-hook.ini. Missing file or key = off.</summary>
    static bool ReadHookFlag(string folder, string key)
    {
        try
        {
            var path = System.IO.Path.Combine(folder, HookDllSettings.IniName);
            if (Read(path) is not { } b) return false;
            return IniText.Parse(b).Get(HookDllSettings.Section, key) is { } v && HookDllSettings.Truthy(v);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public const string SnowIni = "SnowLauncher.ini";
    public static readonly string[] OpeningScreenSkipValues = { "None", "SkipReminder", "SkipBrand", "SkipAll" };

    /// <summary>The SnowLauncher.ini [Game_Config] value that should match, for keys we sync. Null = no known mapping.</summary>
    internal static IEnumerable<(string Key, string? Want)> SnowWanted(IniText? cfg, IniText? lm)
    {
        yield return ("Server", cfg?.Get("config", "Server"));
        yield return ("PCB_IpAddress", cfg?.Get("config", "IpAddress"));
        yield return ("LM_IpAddress", lm?.Get("config", "IpAddress"));
        yield return ("Serial", cfg?.Get("config", "serial"));
        var fl = cfg?.Get("display", "FramerateLimit"); var lfl = lm?.Get("display", "FramerateLimit");
        yield return ("FramerateLimit", lfl is null || string.Equals(fl, lfl, StringComparison.OrdinalIgnoreCase) ? fl : null);
        var sk = cfg?.Get("config", "OpeningScreenSkip");
        yield return ("OpeningScreenSkip", string.Equals(sk, "SkipAll", StringComparison.OrdinalIgnoreCase) ? "3" : null);
    }

    private static IReadOnlyList<string> SnowDiff(IniText snow, IniText? cfg, IniText? lm) =>
        SnowWanted(cfg, lm).Where(w => w.Want is not null && snow.Get("Game_Config", w.Key) is { } have && !string.Equals(have.Trim(), w.Want.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Key).ToList();

    /// <summary>[2026-12-02 item 1] Keys that name a network adapter (e.g. NetworkInterface, AdapterName). Values are only
    /// ever cleared, never invented.</summary>
    internal static bool IsInterfaceKey(string key) =>
        key.Contains("Interface", StringComparison.OrdinalIgnoreCase) || key.Contains("Adapter", StringComparison.OrdinalIgnoreCase);

    internal static void ClearInterfaces(IniText doc, string file, string section, IReadOnlyCollection<string> current, List<ChangeRow> rows)
    {
        foreach (var key in doc.Keys(section).Where(IsInterfaceKey).ToList())
        {
            var v = doc.Get(section, key)?.Trim();
            if (string.IsNullOrEmpty(v) || current.Any(n => string.Equals(n.Trim(), v, StringComparison.OrdinalIgnoreCase))) continue;
            if (doc.Set(section, key, "")) rows.Add(new ChangeRow(file, $"[{section}] {key}", v, "(cleared: not on this PC)"));
        }
    }

    public static string TestModePath(string folder) => System.IO.Path.Combine(folder, "29", "testmode_pcb.json");

    // ---------------- preview ----------------

    public GameFolderPreview Preview(string name, GameFolderEdit edit)
    {
        var e = Find(name);
        var rows = new List<ChangeRow>();
        var notes = new List<string>();
        var writes = new List<FileWrite>();
        var cfgPath = System.IO.Path.Combine(e.Path, ConfigIni);
        var lmPath = System.IO.Path.Combine(e.Path, LmIni);
        var tmPath = TestModePath(e.Path);
        var cfgB = Read(cfgPath); var lmB = Read(lmPath); var tmB = Read(tmPath);
        var cfg = cfgB is null ? null : IniText.Parse(cfgB);
        var lm = lmB is null ? null : IniText.Parse(lmB);

        void Ini(IniText? doc, string file, string section, string key, string? value, bool sensitive = false)
        {
            if (value is null) return;
            if (doc is null) { notes.Add($"{file} not found; {key} not written."); return; }
            var before = doc.Get(section, key);
            if (doc.Set(section, key, value))
                rows.Add(new ChangeRow(file, $"[{section}] {key}", sensitive ? (before is null ? "(none)" : Hidden) : before ?? "(none)", sensitive ? "(new random value)" : value));
        }

        if (edit.Server is not null)
        {
            var s = GameOptions.NormalizeServer(edit.Server) ?? throw new GameFolderException("Card server address: use host or host:port (letters, digits, dots).");
            Ini(cfg, ConfigIni, "config", "Server", s);
            if (edit.ServerAlsoLm && lm is not null) Ini(lm, LmIni, "config", "Server", s);
        }
        if (edit.PcbIp is not null) { if (!GameOptions.IsIPv4(edit.PcbIp)) throw new GameFolderException("Cab (PCB) IP must be an IPv4 address."); if (IPAddress.TryParse(edit.PcbIp.Trim(), out var pcb) && IPAddress.IsLoopback(pcb)) throw new GameFolderException("The game cannot use a loopback address. Pick this PC's network address."); Ini(cfg, ConfigIni, "config", "IpAddress", edit.PcbIp.Trim()); }
        if (edit.LmIp is not null) { if (!GameOptions.IsIPv4(edit.LmIp)) throw new GameFolderException("LM IP must be an IPv4 address."); if (IPAddress.TryParse(edit.LmIp.Trim(), out var lmIp) && IPAddress.IsLoopback(lmIp)) throw new GameFolderException("The game cannot use a loopback address. Pick this PC's network address."); Ini(lm, LmIni, "config", "IpAddress", edit.LmIp.Trim()); }
        if (edit.EnableLmSocketHook && lm is not null) Ini(lm, LmIni, "config", "DisableSocketHook", "False");
        static string B(bool v) => v ? "True" : "False";
        if (edit.Windowed is bool w) Ini(cfg, ConfigIni, "config", "Windowed", B(w));
        if (edit.BorderlessWindow is bool bw) Ini(cfg, ConfigIni, "config", "BorderlessWindow", B(bw));
        if (edit.FramerateLimit is bool fl) Ini(cfg, ConfigIni, "display", "FramerateLimit", B(fl));
        if (edit.Resolution is not null)
        {
            var r = GameOptions.Resolutions.FirstOrDefault(x => x.Equals(edit.Resolution.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw new GameFolderException("Unknown resolution.");
            Ini(cfg, ConfigIni, "display", "Resolution", r);
        }
        string Skip(string v) => OpeningScreenSkipValues.FirstOrDefault(x => x.Equals(v.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw new GameFolderException("Opening screen skip: None, SkipReminder, SkipBrand or SkipAll.");
        if (edit.OpeningScreenSkip is not null) Ini(cfg, ConfigIni, "config", "OpeningScreenSkip", Skip(edit.OpeningScreenSkip));
        if (edit.LmResolution is not null || edit.LmWindowed is not null || edit.LmBorderlessWindow is not null || edit.LmFramerateLimit is not null || edit.LmOpeningScreenSkip is not null)
        {
            if (lm is null) notes.Add("lmnfig.ini not found; the LM window settings were not written.");
            else
            {
                if (edit.LmResolution is not null)
                    Ini(lm, LmIni, "display", "Resolution", GameOptions.Resolutions.FirstOrDefault(x => x.Equals(edit.LmResolution.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw new GameFolderException("Unknown LM resolution."));
                if (edit.LmWindowed is bool lw) Ini(lm, LmIni, "config", "Windowed", B(lw));
                if (edit.LmBorderlessWindow is bool lb) Ini(lm, LmIni, "config", "BorderlessWindow", B(lb));
                if (edit.LmFramerateLimit is bool lf) Ini(lm, LmIni, "display", "FramerateLimit", B(lf));
                if (edit.LmOpeningScreenSkip is not null) Ini(lm, LmIni, "config", "OpeningScreenSkip", Skip(edit.LmOpeningScreenSkip));
            }
        }
        bool Is8kNotBorderless(IniText? d) => d is not null && string.Equals(d.Get("display", "Resolution"), "8k", StringComparison.OrdinalIgnoreCase)
            && !(string.Equals(d.Get("config", "Windowed"), "True", StringComparison.OrdinalIgnoreCase) && string.Equals(d.Get("config", "BorderlessWindow"), "True", StringComparison.OrdinalIgnoreCase));
        if (Is8kNotBorderless(cfg)) notes.Add("8k on the cab needs Windowed and Borderless window both on.");
        if (Is8kNotBorderless(lm)) notes.Add("8k on the LM needs Windowed and Borderless window both on.");
        // [2026-12-09] bngrw.dll reads [display] FramerateLimit only when [config] Windowed=True (read once at game start).
        if (edit.FramerateLimit == true && cfg is not null && !string.Equals(cfg.Get("config", "Windowed"), "True", StringComparison.OrdinalIgnoreCase))
            notes.Add("Frame limit only works in a window or borderless, so it does nothing in full screen.");
        if (edit.RandomizeSerial)
        {
            if (cfg is null) throw new GameFolderException("config.ini not found; can't set a serial.");
            var taken = List().Where(o => o.Name != e.Name).Select(o => Read(System.IO.Path.Combine(o.Path, ConfigIni)) is { } b ? IniText.Parse(b).Get("config", "serial") : null)
                .Append(cfg.Get("config", "serial"));
            Ini(cfg, ConfigIni, "config", "serial", GameOptions.NewSerial(taken), sensitive: true);
        }
        if (edit.KeyboardEnabled is bool ke) { Ini(cfg, ConfigIni, "keyboard", "Enabled", B(ke)); if (edit.KeyboardAlsoLm && lm is not null) Ini(lm, LmIni, "keyboard", "Enabled", B(ke)); }
        if (edit.Keyboard is { } kb)
            foreach (var (k, v) in kb)
            {
                if (!GameOptions.KeyboardFields.Contains(k)) throw new GameFolderException($"Unknown keyboard field {k}.");
                var norm = GameOptions.NormalizeKeyList(v, out var bad) ?? throw new GameFolderException($"{k}: '{bad}' is not a key name the game knows.");
                Ini(cfg, ConfigIni, "keyboard", k, norm);
                if (edit.KeyboardAlsoLm && lm is not null) Ini(lm, LmIni, "keyboard", k, norm);
            }
        if (edit.Controller is { } ct)
            foreach (var (k, v) in ct)
            {
                if (!GameOptions.ControllerFields.Contains(k) || !GameOptions.IsControllerValue(k, v.Trim())) throw new GameFolderException($"Controller {k}: value not allowed.");
                Ini(cfg, ConfigIni, "controller", k, v.Trim());
            }

        // SnowLauncher.ini: only keys already in [Game_Config], only when this save changes the matching value.
        var snowPath = System.IO.Path.Combine(e.Path, SnowIni);
        var snowB = edit.AlsoSnowLauncher ? Read(snowPath) : null;
        if (snowB is not null && (cfg is not null || lm is not null))
        {
            var snow = IniText.Parse(snowB);
            var cfg0 = cfgB is null ? null : IniText.Parse(cfgB); var lm0 = lmB is null ? null : IniText.Parse(lmB);
            var before = SnowWanted(cfg0, lm0).ToDictionary(w => w.Key, w => w.Want);
            foreach (var (k, want) in SnowWanted(cfg, lm))
            {
                var force = edit.SnowForceAddresses && k is "Server" or "PCB_IpAddress" or "LM_IpAddress";
                if (want is null || (!force && string.Equals(before[k], want, StringComparison.Ordinal)) || snow.Get("Game_Config", k) is null) continue;
                var sens = k == "Serial";
                var old = snow.Get("Game_Config", k);
                if (snow.Set("Game_Config", k, want))
                    rows.Add(new ChangeRow(SnowIni, "[Game_Config] " + k, sens ? Hidden : old ?? "(none)", sens ? "(same new value as config.ini)" : want));
            }
            if (edit.SnowInterfaceName is { Length: > 0 } nicName)
                foreach (var k in new[] { "PCB_InterfaceName", "LM_InterfaceName" })
                    if (snow.Get("Game_Config", k) is { } oldNic && !string.Equals(oldNic.Trim(), nicName, StringComparison.Ordinal) && snow.Set("Game_Config", k, nicName))
                        rows.Add(new ChangeRow(SnowIni, "[Game_Config] " + k, oldNic.Length == 0 ? "(empty)" : oldNic, nicName));
            if (edit.ClearStaleInterfaces is { } nicsS) ClearInterfaces(snow, SnowIni, "Game_Config", nicsS, rows);
            var nb = snow.ToBytes(); if (!SidecarBackup.Same(snowB, nb)) writes.Add(new FileWrite(snowPath, snowB, nb));
        }
        if (edit.FullDevMenu is bool dm)
        {
            var known = DevMenuSupport.DllKnowsKey(e.Path);
            if (known is null) notes.Add("bngrw.dll not found in this folder; the dev menu setting was not written.");
            else if (known == false) notes.Add("This folder's bngrw.dll doesn't read EnableFullDevMenu, so the setting would do nothing; not written.");
            else
            {
                Ini(cfg, ConfigIni, DevMenuSupport.Section, DevMenuSupport.Key, B(dm));
                if (edit.FullDevMenuAlsoLm && lm is not null) Ini(lm, LmIni, DevMenuSupport.Section, DevMenuSupport.Key, B(dm));
                if (dm)
                {
                    notes.Add("The dev menu is read when the cab starts; restart the cab. It is the last item of the Test menu.");
                    if (tmB is not null && TestModeFile.TryParse(tmB, out var dtm, out _))
                    {
                        foreach (var (i, label) in DevMenuSupport.ForcedWhenOff)
                            if (dtm!.Ints.TryGetValue(DevMenuSupport.DebugParamKey(i), out var v) && v.Value == 0)
                                notes.Add($"With the dev menu on, {label} comes from the Debug parameter editor and is 0 here; turn it on there if online play needs it.");
                        if (dtm!.Ints.TryGetValue(DevMenuSupport.WanGroupKey, out var g) && g.Value != 0)
                            notes.Add($"With the dev menu on, wanMatchingGroupId ({g.Value}) is sent to the matchmaker, so this cab only matches cabs with the same value.");
                    }
                }
            }
        }

        if (edit.ClearStaleInterfaces is { } nics)
        {
            if (cfg is not null) ClearInterfaces(cfg, ConfigIni, "config", nics, rows);
            if (lm is not null) ClearInterfaces(lm, LmIni, "config", nics, rows);
        }
        if (cfg is not null && cfgB is not null) { var nb = cfg.ToBytes(); if (!SidecarBackup.Same(cfgB, nb)) writes.Add(new FileWrite(cfgPath, cfgB, nb)); }
        if (lm is not null && lmB is not null) { var nb = lm.ToBytes(); if (!SidecarBackup.Same(lmB, nb)) writes.Add(new FileWrite(lmPath, lmB, nb)); }

        // testmode_pcb.json: TERMINAL No., battleMode, and Dev menu options (keyDelay, debug flags, matching IDs).
        var tmSet = new Dictionary<string, long>(StringComparer.Ordinal);
        var wantDev = edit.KeyDelay is not null || edit.DebugParam6 is not null || edit.DebugParam27 is not null
            || edit.WanMatchingGroupId is not null || edit.LanMatchingGroupId is not null
            || edit.InitWinstreakCount is not null || edit.RouteBattleStageNum is not null
            || (edit.TestMenu is { Count: > 0 });
        if (edit.Terminal is not null || edit.BattleModeOnline || wantDev || WantUseGamePad(edit) is not null)
        {
            if (tmB is null) notes.Add("29\\testmode_pcb.json not found; TERMINAL No. / battleMode / Dev menu / Test menu options not written (it is created by the game's test menu).");
            else if (!TestModeFile.TryParse(tmB, out var tm, out var why)) notes.Add("testmode_pcb.json: " + why);
            else
            {
                if (edit.Terminal is int t)
                {
                    if (t is < 1 or > 16) throw new GameFolderException("TERMINAL No. is 1-16.");
                    if (!tm!.Ints.TryGetValue(TestModeFile.NetworkIdKey, out var cur)) notes.Add("testmode_pcb.json has no TERMINAL No. entry; not written.");
                    else if (cur.Value != t - 1)
                    {
                        tmSet[TestModeFile.NetworkIdKey] = t - 1;
                        rows.Add(new ChangeRow("29\\testmode_pcb.json", "TERMINAL No.", $"{cur.Value + 1} (PCB_{cur.Value:00})", $"{t} (PCB_{t - 1:00})"));
                    }
                }
                if (edit.BattleModeOnline)
                    foreach (var (k, v) in tm!.Ints.Where(kv => TestModeFile.IsBattleModeKey(kv.Key) && kv.Value.Value != 0).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        tmSet[k] = 0;
                        rows.Add(new ChangeRow("29\\testmode_pcb.json", TestModeFile.Short(k), v.Value.ToString(), "0 (online)"));
                    }
                if (WantUseGamePad(edit) is bool padOn)
                {
                    var target = padOn ? 1 : 0;
                    if (!tm!.Ints.TryGetValue(TestModeFile.UseGamePadKey, out var ug)) notes.Add("testmode_pcb.json has no Gamepad (useGamePad) entry; turn it on in the test menu.");
                    else if (ug.Value != target)
                    {
                        tmSet[TestModeFile.UseGamePadKey] = target;
                        rows.Add(new ChangeRow("29\\testmode_pcb.json", "Gamepad (useGamePad)", $"{ug.Value} ({(ug.Value == 1 ? "on" : "off")})", $"{target} ({(padOn ? "on" : "off")})"));
                    }
                }
                ApplyDevMenu(edit, tm!, tmSet, rows, notes);
                ApplyTestMenu(edit, tm!, tmSet, rows, notes);
                if (tmSet.Count > 0)
                {
                    if (!TestModeFile.TryPatch(tmB, tmSet, out var patched, out var pwhy)) throw new GameFolderException("testmode_pcb.json: " + pwhy);
                    writes.Add(new FileWrite(tmPath, tmB, patched!));
                }
            }
        }

        // [2026-12-08] VsyncOff in this cab's own xinput-hook.ini (only this cab; only that one key line changes).
        if (edit.VsyncOff is bool vo)
        {
            var hookPath = System.IO.Path.Combine(e.Path, HookDllSettings.IniName);
            var hookB = Read(hookPath);
            if (hookB is null) notes.Add("xinput-hook.ini not found in this folder (the hook isn't installed here), so VSync on was not changed.");
            else
            {
                var hook = IniText.Parse(hookB);
                var had = hook.Get(HookDllSettings.Section, "VsyncOff");
                var want = vo ? "1" : "0";
                var wasOn = had is not null && HookDllSettings.Truthy(had);
                if (wasOn != vo)
                {
                    if (had is null)
                        hook.AddMissing(HookDllSettings.Section, "VsyncOff", want, HookDllSettings.Extra.Single(k => k.Key == "VsyncOff").Note);
                    else
                        hook.Set(HookDllSettings.Section, "VsyncOff", want);
                    var hb = HookDllSettings.CrlfNoBom(hook.ToBytes());
                    writes.Add(new FileWrite(hookPath, hookB, hb));
                    // [2026-12-12] The Graphics tab shows "VSync on", so the preview speaks in VSync terms too (VsyncOff=1 means VSync off).
                    rows.Add(new ChangeRow(HookDllSettings.IniName, "[hook] VSync on (VsyncOff)", (had is null ? "(none)" : had.Trim()) + (wasOn ? ": VSync off" : ": VSync on"), want + (vo ? ": VSync off" : ": VSync on")));
                }
            }
        }

        // [2026-11-19] Every file that would be written must show at least one row, so nothing changes unseen.
        foreach (var fw in writes)
        {
            var rel = System.IO.Path.GetRelativePath(e.Path, fw.Path).Replace('/', '\\');
            if (!rows.Any(r => string.Equals(r.File, rel, StringComparison.OrdinalIgnoreCase)))
                rows.Add(new ChangeRow(rel, "(other lines in this file)", "", "changed"));
        }
        if (writes.Count > 0) notes.Insert(0, $"{writes.Count} file(s) will change: {string.Join(", ", writes.Select(x => System.IO.Path.GetRelativePath(e.Path, x.Path).Replace('/', '\\')))}. Each is backed up first.");
        var running = _running.RunningIn(e.Path);
        if (running is not null) notes.Add("This cab is running: changes apply after the cab restarts.");
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        foreach (var old in _pending.Where(p => _now() - p.Value.Created > TimeSpan.FromMinutes(30)).Select(p => p.Key).ToList()) _pending.TryRemove(old, out _);
        if (writes.Count > 0) _pending[id] = new Pending(e.Path, Fingerprint(e.Path), writes, _now());
        if (rows.Count == 0 && notes.Count == 0) notes.Add("Nothing to change: the files already have these values.");
        return new GameFolderPreview(writes.Count > 0 ? id : "", e.Path, e.Name, rows, notes, running);
    }

    private static string Fingerprint(string folder)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var p in new[] { System.IO.Path.Combine(folder, ConfigIni), System.IO.Path.Combine(folder, LmIni), TestModePath(folder), System.IO.Path.Combine(folder, SnowIni), System.IO.Path.Combine(folder, HookDllSettings.IniName) })
        {
            h.AppendData(System.Text.Encoding.UTF8.GetBytes(p + "|"));
            if (Read(p) is { } bytes) h.AppendData(bytes); else h.AppendData("missing"u8);
        }
        return Convert.ToHexString(h.GetHashAndReset());
    }

    // ---------------- apply / undo ----------------

    private int _busy;
    /// <summary>True while a save or undo is writing files (the updater waits for it).</summary>
    public bool Busy => Volatile.Read(ref _busy) > 0;

    /// <summary>Optional catalog of timestamped hook and config copies under exvs2-backups/.</summary>
    public FolderBackups? Catalog { get; set; }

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
            var done = new List<(string Path, string Backup)>();
            try
            {
                if (Fingerprint(p.Folder) != p.Fingerprint) return new(false, "Not saved: the files changed since the preview (stale). Preview again.", Array.Empty<string>());
                foreach (var w in p.Writes)
                {
                    var current = Read(w.Path) ?? File.ReadAllBytes(w.Path);
                    if (SidecarBackup.Same(current, w.After)) continue;
                    Catalog?.Snapshot(p.Folder, w.Path, force: false, move: false, note: "Before game folder save");
                    if (!SidecarBackup.WriteIfChanged(w.Path, w.After)) continue;
                    var bak = SidecarBackup.PathOf(w.Path);
                    done.Add((w.Path, bak));
                    var written = Read(w.Path) ?? File.ReadAllBytes(w.Path);
                    if (!written.AsSpan().SequenceEqual(w.After)) throw new IOException("read-back check failed for " + System.IO.Path.GetFileName(w.Path));
                }
                if (done.Count == 0) return new(true, "Nothing to change: the files already have these values.", Array.Empty<string>());
            }
            catch (Exception ex)
            {
                foreach (var (path, bak) in done) { try { File.Copy(bak, path, true); } catch { } }
                _log?.Error("gamefolders", $"save failed in {System.IO.Path.GetFileName(p.Folder)} ({ex.Message}); files put back");
                if (CabFileIo.IsLock(ex))
                {
                    var file = done.LastOrDefault().Path is { } last ? System.IO.Path.GetFileName(last) : "a settings file";
                    return new(false, CabFileIo.LockedMessage(file) + (done.Count > 0 ? " Every file was put back." : " Nothing was changed."), Array.Empty<string>());
                }
                return new(false, "Not saved: " + ex.Message + ". Every file was put back.", Array.Empty<string>());
            }
            foreach (var (path, _) in done) Prune(path);
            var hist = History();
            hist.Add(new SaveRecord { Folder = p.Folder, At = _now(), Files = done.Select(d => new[] { d.Path, d.Backup }).ToList() });
            SaveHistory(hist);
            var names = done.Select(d => System.IO.Path.GetRelativePath(p.Folder, d.Path)).ToList();
            _log?.Info("gamefolders", $"saved {string.Join(", ", names)} in {System.IO.Path.GetFileName(p.Folder)} (backups made)");
            var running = _running.RunningIn(p.Folder);
            return new(true, running is null
                ? "Saved. Backups were made first; Undo puts them back."
                : "Saved. The cab is running: changes apply after the cab restarts. Backups were made first; Undo puts them back.", names);
        }
    }

    public GameFolderResult Undo(string name)
    {
        Interlocked.Increment(ref _busy);
        try { return UndoCore(name); } finally { Interlocked.Decrement(ref _busy); }
    }

    private GameFolderResult UndoCore(string name)
    {
        var e = Find(name);
        lock (_gate)
        {
            if (_running.RunningIn(e.Path) is { } why) return new(false, "Not undone: " + why + " Undo moves files and stays blocked while the cab is running.", Array.Empty<string>());
            var hist = History();
            var last = hist.LastOrDefault(h => CabRunningCheck.Norm(h.Folder) == CabRunningCheck.Norm(e.Path));
            if (last is null) return new(false, "Nothing to undo for this folder.", Array.Empty<string>());
            foreach (var f in last.Files)
            {
                if (!File.Exists(f[1])) return new(false, "A backup file is missing; nothing was changed.", Array.Empty<string>());
            }
            foreach (var f in last.Files)
                File.Copy(f[1], f[0], overwrite: true);
            hist.Remove(last);
            SaveHistory(hist);
            var names = last.Files.Select(f => System.IO.Path.GetRelativePath(e.Path, f[0])).ToList();
            _log?.Info("gamefolders", $"undid the last save in {e.Name}: {string.Join(", ", names)}");
            return new(true, "Undone: the files are back to how they were before the last save.", names);
        }
    }

    private SaveRecord? LastSave(string folder) => History().LastOrDefault(h => CabRunningCheck.Norm(h.Folder) == CabRunningCheck.Norm(folder));

    private sealed record HistoryMemo(long Len, DateTime Stamp, IReadOnlyList<SaveRecord> List);
    private volatile HistoryMemo? _historyMemo;

    private List<SaveRecord> History()
    {
        if (!File.Exists(_historyFile)) return new();
        // [2026-12-05 settings freeze] Every State() asked for the last save; the file is read again only when it changed.
        try
        {
            var fi = new FileInfo(_historyFile);
            if (_historyMemo is { } m && m.Len == fi.Length && m.Stamp == fi.LastWriteTimeUtc) return new List<SaveRecord>(m.List);   // a copy: callers add to it
            var list = JsonSerializer.Deserialize<List<SaveRecord>>(File.ReadAllText(_historyFile)) ?? new();
            _historyMemo = new HistoryMemo(fi.Length, fi.LastWriteTimeUtc, list.ToList());
            return list;
        }
        catch (JsonException) { return new(); }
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
        var dir = System.IO.Path.GetDirectoryName(path);
        if (dir is not null) SidecarBackup.CollapseDirectory(dir);
    }

    private static long? DevInt(TestModeFile.Parsed tm, string key) =>
        tm.Ints.TryGetValue(key, out var v) ? v.Value : null;

    private static DevMenuOptions ReadDevOptions(TestModeFile.Parsed tm) => new(
        (int?)DevInt(tm, DevMenuSupport.KeyDelayKey),
        (int?)DevInt(tm, DevMenuSupport.DebugParamKey(6)),
        (int?)DevInt(tm, DevMenuSupport.DebugParamKey(27)),
        (int?)DevInt(tm, DevMenuSupport.WanGroupKey),
        (int?)DevInt(tm, DevMenuSupport.LanGroupKey),
        (int?)DevInt(tm, DevMenuSupport.InitWinstreakKey),
        (int?)DevInt(tm, DevMenuSupport.RouteBattleStageKey));

    private static (string Key, int? Want)[] DevMenuWants(GameFolderEdit edit) => new (string, int?)[]
    {
        (DevMenuSupport.KeyDelayKey, edit.KeyDelay),
        (DevMenuSupport.DebugParamKey(6), edit.DebugParam6),
        (DevMenuSupport.DebugParamKey(27), edit.DebugParam27),
        (DevMenuSupport.WanGroupKey, edit.WanMatchingGroupId),
        (DevMenuSupport.LanGroupKey, edit.LanMatchingGroupId),
        (DevMenuSupport.InitWinstreakKey, edit.InitWinstreakCount),
        (DevMenuSupport.RouteBattleStageKey, edit.RouteBattleStageNum),
    };

    private static string DevAfter(string key, long v) =>
        key == DevMenuSupport.KeyDelayKey ? $"{v} frames" :
        key == DevMenuSupport.DebugParamKey(6) || key == DevMenuSupport.DebugParamKey(27) ? (v == 0 ? "0 (off)" : "1 (on)") :
        v.ToString();

    private static void ApplyDevMenu(GameFolderEdit edit, TestModeFile.Parsed tm, Dictionary<string, long> tmSet, List<ChangeRow> rows, List<string> notes)
    {
        foreach (var (key, want) in DevMenuWants(edit))
        {
            if (want is not int n) continue;
            var spec = DevMenuSupport.EditableOptions.First(x => x.Key == key);
            if (n < spec.Min || n > spec.Max)
                throw new GameFolderException($"{spec.Setting} is {spec.Min}–{spec.Max}.");
            if (!tm.Ints.TryGetValue(key, out var cur))
            {
                notes.Add($"testmode_pcb.json has no {spec.Setting} entry; not written.");
                continue;
            }
            if (cur.Value == n) continue;
            tmSet[key] = n;
            rows.Add(new ChangeRow("29\\testmode_pcb.json", spec.Setting, DevAfter(key, cur.Value), DevAfter(key, n)));
            if (key == DevMenuSupport.WanGroupKey && n != 0)
                notes.Add($"With wanMatchingGroupId at {n}, this cab only matches cabs with the same online matching ID.");
        }
    }

    private static IReadOnlyDictionary<string, int?>? ReadTestMenu(TestModeFile.Parsed? tm)
    {
        if (tm is null) return null;
        var d = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var o in TestMenuOptions.All)
            d[o.Key] = tm.Ints.TryGetValue(o.Key, out var v) ? (int)v.Value : null;
        return d;
    }

    private static void ApplyTestMenu(GameFolderEdit edit, TestModeFile.Parsed tm, Dictionary<string, long> tmSet, List<ChangeRow> rows, List<string> notes)
    {
        if (edit.TestMenu is not { Count: > 0 } want) return;
        foreach (var (key, n) in want)
        {
            var spec = TestMenuOptions.Find(key) ?? throw new GameFolderException($"{TestModeFile.Short(key)} is not a TEST menu setting this editor can change.");
            if (n < spec.Min || n > spec.Max)
                throw new GameFolderException($"{spec.Setting} is {spec.Min}–{spec.Max}.");
            if (!tm.Ints.TryGetValue(key, out var cur))
            {
                notes.Add($"testmode_pcb.json has no {spec.Setting} entry; not written.");
                continue;
            }
            if (cur.Value == n) continue;
            tmSet[key] = n;
            rows.Add(new ChangeRow("29\\testmode_pcb.json", spec.Setting, TestMenuOptions.Format(spec, cur.Value), TestMenuOptions.Format(spec, n)));
        }
    }
}

public sealed class GameFolderException(string message, Exception? inner = null) : Exception(message, inner);
