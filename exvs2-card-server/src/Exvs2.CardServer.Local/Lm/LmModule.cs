using Exvs2.CardServer.Core.Security.Secrets;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Session;

namespace Exvs2.CardServer.Local.Lm;

public enum LmMode { Local, Relay, Official, Lite, Custom, Off }
public enum LmState { Off, Checking, Running, Blocked, Error }

/// <summary>Stand-in / Official / Lite LM settings, stored in data/client.json (never in data/lm.json).
/// The relay token lives in data/relay.token and the private LM join code in data/lm.code, never here.</summary>
public sealed class LmSettings
{
    public LmMode Mode { get; set; } = LmMode.Local;
    /// <summary>Experimental separate local LM per mapped game folder. Default off. No adapter or game-file edits.</summary>
    public bool OneLmPerCab { get; set; }
    public List<CabLmBinding> CabLms { get; set; } = new();
    // Set only on a child managed by the fleet, never accepted from client.json or the API.
    [JsonIgnore] internal bool IsPerCabMember { get; set; }
    /// <summary>This PC's LAN IPv4 the cabs use, or "auto".</summary>
    public string LanIp { get; set; } = "auto";
    public string HubHost { get; set; } = "";
    public int HubPort { get; set; } = 48100;
    /// <summary>Named LM on the hub (empty: the hub's default).</summary>
    public string Lm { get; set; } = "";
    /// <summary>
    /// Look for another LM on this LAN before starting (milliseconds; 0 = skip).
    /// A cab-shaped discovery probe is sent so an official LM can reply immediately. 800 ms is enough
    /// when it does. The old 5500 ms default was one announce interval plus a margin, used when we only listened.
    /// </summary>
    public int DetectMs { get; set; } = 800;
    /// <summary>
    /// Off by default. When on, the built-in LM starts even if another LM is announcing on this LAN, and it
    /// stays running if another LM appears later. Two LMs that a cab can hear still make that cab show 21-11.
    /// </summary>
    public bool IgnoreOtherLms { get; set; }
    /// <summary>Private LM join code. Not written to client.json; see <see cref="JsonIgnoreAttribute"/>.</summary>
    [JsonIgnore]
    public string? LmCode { get; set; }
    public int Seats { get; set; } = 16;
    public int DiscoveryPort { get; set; } = 49000;
    public int SessionPort { get; set; } = 48000;
    public uint Group { get; set; } = 3;
    /// <summary>Blank = this PC's machine name.</summary>
    public string RelayId { get; set; } = "";
    /// <summary>Drop a quiet cab after this many seconds with no packets (standalone relay CLI default is 15; the embedded relay used 120).</summary>
    public int IdleSeconds { get; set; } = 120;
    /// <summary>After a quiet cab is dropped, keep its seat this many seconds for the same cab (RelayOptions.IdleHoldMs, default 60).</summary>
    public int IdleHoldSeconds { get; set; } = 60;
    /// <summary>How often the built-in LM broadcasts itself, in milliseconds; 0 = off (RelayOptions.AnnounceIntervalMs, default 5000).</summary>
    public int AnnounceIntervalMs { get; set; } = 5000;
    /// <summary>Wait this many seconds before retrying after the hub refused the join (RelayOptions.JoinRetryMs, default 30).</summary>
    public int JoinRetrySeconds { get; set; } = 30;
    /// <summary>Give up on a quiet hub connection after this many seconds (RelayOptions.DeadAfterMs, default 15).</summary>
    public int DeadAfterSeconds { get; set; } = 15;
    /// <summary>Local IPv4 for the hub TCP connection on a multi-homed PC. Blank = any (RelayOptions.HubLocalAddress).</summary>
    public string HubBindIp { get; set; } = "";
    /// <summary>keep (default) or replace when a second cab takes a live seat.</summary>
    public string SeatConflict { get; set; } = "keep";
    /// <summary>Only serve these cab IPv4s. Empty = all.</summary>
    public List<string> AllowCabs { get; set; } = new();
    /// <summary>Answer from the built-in LM while the hub is unreachable (relay mode).</summary>
    public bool LocalFallback { get; set; } = true;
    /// <summary>[2026-11-24] Built-in LM: take the replay each cab offers after a match and save it into the LM folder's
    /// 29/replay_store with a replay_list.json entry, like the official LM does in its own folder.</summary>
    public bool SaveReplays { get; set; } = true;
    /// <summary>[2026-11-24] Built-in LM: write a payload-free journal of what each cab asks the LM (ULG id, flag, length,
    /// RPC name, "unanswered") to data/logs/lm-traffic-YYYYMMDD.jsonl. No message bytes, card ids or names are written.
    /// Used to find what the built-in LM still doesn't answer (EXV-22, names blank after the first match).</summary>
    public bool TrafficLog { get; set; } = true;
    /// <summary>Game folder whose 29/replay_store gets the replays. Blank = the folder of the official LM exe (Official LM
    /// exe setting, else the first game folder that has vsac29_Release_LM.exe), else the first game folder.</summary>
    public string ReplayFolder { get; set; } = "";
    /// <summary>Official Live Monitor exe. Empty = vsac29_Release_LM.exe in the first game folder that has it.</summary>
    public string OfficialExePath { get; set; } = "";
    /// <summary>Lite Monitor exe (LiteMonitor.exe). Its lmnfig.ini sits next to the exe.</summary>
    public string LiteExePath { get; set; } = "";
    public bool LiteSubLmMode { get; set; }
    public bool LiteCpuExclusion { get; set; }
    public bool LiteDeferShutdown { get; set; }
    /// <summary>Custom LM exe (any program started and stopped like Official/Lite). Required when mode is Custom.</summary>
    public string CustomExePath { get; set; } = "";
    /// <summary>Optional arguments for the custom LM exe (one line).</summary>
    public string CustomExeArgs { get; set; } = "";
    /// <summary>Working directory for the custom LM exe. Empty = the exe's folder.</summary>
    public string CustomExeWorkDir { get; set; } = "";
    /// <summary>Seconds to wait after Official/Lite/Custom/stand-in is up before starting cabs (Play). 0-60.</summary>
    public int LmToCabDelaySeconds { get; set; } = 3;
    /// <summary>[2026-11-20 card sign-in] "token" (the hub's shared relay token, default) or "card" (sign in with this
    /// PC's card: no token; the matchmaker at <see cref="HubPassUrl"/> signs a short-lived pass for it).</summary>
    public string HubAuth { get; set; } = "token";
    /// <summary>Base address of the matchmaker that issues hub passes (from the master list row), e.g. http://host:28090.</summary>
    public string HubPassUrl { get; set; } = "";
    /// <summary>The hub's key fingerprint from the master list (43 chars). Empty = not checked.</summary>
    public string HubKey { get; set; } = "";
    /// <summary>Public lookup id of the card that signs in (never its access code or key). Set by the Client when saving.</summary>
    public string HubCardUid { get; set; } = "";
    /// <summary>[2026-11-21] Operator settings the built-in stand-in sends to cabs at boot (free play, CPU/training
    /// mode, battle mode, cab counts). Null = the bytes captured from a real LM. Local mode and the relay's local
    /// fallback only: in relay mode the hub's LM sends its own. Same shape as "lmSettings" in standin.json.</summary>
    public Exvs2LmStandin.Lm.LmBootSettings? BootSettings { get; set; }

    [JsonIgnore] public bool CardSignin => string.Equals(HubAuth, "card", StringComparison.OrdinalIgnoreCase);

    public LmSettings Clone()
    {
        var c = (LmSettings)MemberwiseClone();
        c.AllowCabs = new List<string>(AllowCabs ?? new());
        c.CabLms = (CabLms ?? new()).Select(x => x with { }).ToList();
        c.BootSettings = BootSettings?.Clone();
        return c;
    }

    /// <summary>Copy with the join code cleared, for API replies.</summary>
    public LmSettings PublicView()
    {
        var c = Clone();
        c.LmCode = null;
        return c;
    }

    /// <summary>First problem with these values, or null if they are usable.</summary>
    public string? Validate()
    {
        if (OneLmPerCab && Mode is not (LmMode.Local or LmMode.Relay or LmMode.Off)) return "One LM per cab works with the built-in LM only (Local or Relay mode).";
        if (OneLmPerCab && Mode is (LmMode.Local or LmMode.Relay) && CabLmFleet.Validate(CabLms, Mode == LmMode.Relay) is { } fleetBad) return fleetBad;
        if (HubPort is < 1 or > 65535) return "Hub port must be 1-65535.";
        if (DetectMs is < 0 or > 15_000) return "Detect wait must be 0-15000 milliseconds.";
        if (Seats is < 1 or > 16) return "Seats must be 1-16.";
        if (DiscoveryPort is < 1 or > 65535) return "Discovery port must be 1-65535.";
        if (SessionPort is < 0 or > 65535) return "Session port must be 0-65535.";
        if (DiscoveryPort + Seats - 1 > 65535) return "Discovery port plus seats runs past port 65535.";
        if (SessionPort != 0 && SessionPort >= DiscoveryPort && SessionPort < DiscoveryPort + Seats)
            return "Session port overlaps the discovery ports.";
        if (IdleSeconds is < 1 or > 3600) return "Idle timeout must be 1-3600 seconds.";
        if (IdleHoldSeconds is < 0 or > 600) return "Seat hold after drop must be 0-600 seconds.";
        if (AnnounceIntervalMs is < 0 or > 600_000) return "Announce interval must be 0-600000 milliseconds (0 turns announces off).";
        if (JoinRetrySeconds is < 1 or > 600) return "Hub join retry must be 1-600 seconds.";
        if (DeadAfterSeconds is < 1 or > 600) return "Hub quiet timeout must be 1-600 seconds.";
        if (!string.IsNullOrWhiteSpace(HubBindIp) && !GameOptions.IsIPv4(HubBindIp.Trim())) return "Hub bind IP must be blank or an IPv4 address.";
        if (BootSettings?.Validate("LM boot settings") is { Count: > 0 } bootErr) return bootErr[0] + ".";
        if (LmToCabDelaySeconds is < 0 or > 60) return "LM-to-cab delay must be 0-60 seconds.";
        if (SeatConflict is not ("keep" or "replace")) return "Seat conflict must be keep or replace.";
        if (RelayId is { Length: > 64 } || (RelayId ?? "").Any(char.IsControl)) return "Relay ID must be at most 64 characters with no control characters.";
        if (!string.IsNullOrWhiteSpace(LanIp) && !LmLanPick.IsAuto(LanIp) && !GameOptions.IsIPv4(LanIp.Trim()))
            return "LM IP must be auto or an IPv4 address.";
        foreach (var cab in AllowCabs ?? new())
            if (!GameOptions.IsIPv4(cab.Trim())) return $"Allowed cab '{cab}' is not an IPv4 address.";
        if (OfficialExePath is { Length: > 512 } || OfficialExePath.Any(char.IsControl)) return "Official LM path is too long or has a line break.";
        if (LiteExePath is { Length: > 512 } || LiteExePath.Any(char.IsControl)) return "Lite Monitor path is too long or has a line break.";
        if ((ReplayFolder ?? "").Length > 512 || (ReplayFolder ?? "").Any(char.IsControl)) return "Replay folder is too long or has a line break.";
        if (CustomExePath is { Length: > 512 } || CustomExePath.Any(char.IsControl)) return "Custom LM path is too long or has a line break.";
        if (CustomExeArgs is { Length: > 1024 } || (CustomExeArgs ?? "").Any(c => c is '\0' or '\n' or '\r')) return "Custom LM arguments must be one line of at most 1024 characters.";
        if (CustomExeWorkDir is { Length: > 512 } || CustomExeWorkDir.Any(char.IsControl)) return "Custom LM working directory is too long or has a line break.";
        if (Mode == LmMode.Custom)
        {
            if (string.IsNullOrWhiteSpace(CustomExePath)) return "Custom LM needs the path to the executable.";
            try
            {
                if (!File.Exists(Path.GetFullPath(CustomExePath.Trim()))) return "Custom LM wasn't found at that path. Check the path in Settings.";
            }
            catch (Exception) { return "Custom LM path isn't a valid file path."; }
            if (!string.IsNullOrWhiteSpace(CustomExeWorkDir))
            {
                try
                {
                    if (!Directory.Exists(Path.GetFullPath(CustomExeWorkDir.Trim()))) return "Custom LM working directory wasn't found. Leave it blank to use the exe folder.";
                }
                catch (Exception) { return "Custom LM working directory isn't a valid folder path."; }
            }
        }
        if (Mode == LmMode.Relay && string.IsNullOrWhiteSpace(HubHost)) return "Relay mode needs the hub's address. Ask your hub operator for it.";
        if (Mode == LmMode.Relay && HubHostProblem(HubHost) is { } hp) return hp;
        if (LmCode is { Length: > 0 } code && (code.Length > 128 || code.Any(char.IsControl))) return "The private LM join code must be one line of at most 128 characters.";
        if (HubAuth is not ("token" or "card")) return "Hub sign-in must be token or card.";
        if (CardSignin && string.IsNullOrWhiteSpace(HubKey)) return "Card sign-in needs the hub key fingerprint from the master list.";
        if (!string.IsNullOrEmpty(HubKey) && !CardSigninKey(HubKey)) return "The hub key fingerprint is not valid (43 characters from the master list).";
        if (HubCardUid is { Length: > 64 } || (HubCardUid ?? "").Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) return "Card id is not valid.";
        if (Mode == LmMode.Relay && CardSignin && PassUrlProblem(HubPassUrl) is { } pp) return pp;
        return null;
    }

    /// <summary>
    /// [2026-11-20] Why <paramref name="host"/> can't be a hub address, or null when it can: an IPv4/IPv6 address, or a DNS
    /// name (letters, digits, hyphens, dots; at least one dot, or "localhost"). A relay token pasted into this box (long,
    /// no dots, base64 characters like _ or =) is the common mistake and gets its own message. The value is never echoed.
    /// </summary>
    public static string? HubHostProblem(string? host, string? relayToken = null)
    {
        var h = (host ?? "").Trim();
        if (h.Length == 0) return null;
        const string tokenMsg = "The Hub host box has the relay token in it. Put the hub's address there (a name like hub.example.com or an IP address), and the token in the Relay token box.";
        if (relayToken is { Length: > 0 } t && string.Equals(h, t.Trim(), StringComparison.Ordinal)) return tokenMsg;
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];
        if (System.Net.IPAddress.TryParse(h, out var ip) && (h.Contains(':') || h.Count(c => c == '.') == 3)) return null;
        bool tokenLike = !h.Contains('.') && h.Length >= 20 && h.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+' or '/' or '=');
        if (tokenLike) return tokenMsg;
        if (h.Contains("://") || h.Contains('/') ) return "Hub host is just the address, without http:// or a path (the port goes in Hub port).";
        if (h.Contains(':')) return "Hub host is just the address; put the port in the Hub port box.";
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return null;
        var labels = h.TrimEnd('.').Split('.');
        bool okName = h.Length <= 253 && labels.Length >= 2 && labels.All(l => l.Length is >= 1 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && l[0] != '-' && l[^1] != '-')
                      && !labels[^1].All(char.IsAsciiDigit);
        return okName ? null : "Hub host must be the hub's address: a name like hub.example.com or an IP address. Ask your hub operator for it.";
    }

    public static bool CardSigninKey(string? s) => s is { Length: 43 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>[2026-11-20 card sign-in] Normalized http(s)://host[:port] of the pass issuer, or null.</summary>
    public static string? NormalizePassUrl(string? raw)
    {
        var t = (raw ?? "").Trim();
        if (t.Length is 0 or > 200) return null;
        if (!t.Contains("://", StringComparison.Ordinal)) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        if (u.Scheme == "http" && !u.IsLoopback) return null;
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/match", StringComparison.OrdinalIgnoreCase)) path = path[..^6];
        if (path.Length > 0) return null;
        return $"{u.Scheme}://{u.Authority}";
    }

    public static string? PassUrlProblem(string? raw) => NormalizePassUrl(raw) is null
        ? "Card sign-in needs the matchmaker that signs hub passes. Pick the hub's LM from the master list (Setup → Master list) to fill it in."
        : null;

    public const string OfficialExeName = "vsac29_Release_LM.exe";
    public const string LiteExeName = "LiteMonitor.exe";

    public static string? SuggestedLitePath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;
        var p = Path.Combine(home, "Downloads", "LiteMonitor-v2.0.0-win64", LiteExeName);
        return File.Exists(p) ? p : null;
    }

    /// <summary>[2026-11-24] Where the built-in LM saves replays (see <see cref="ReplayFolder"/>), or null when there is
    /// no existing folder to use.</summary>
    public static string? ResolveReplayFolder(string? configured, string? officialExeConfigured, IReadOnlyList<string> gameFolders)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var c = Path.GetFullPath(configured.Trim());
            return Directory.Exists(c) ? c : null;
        }
        var exe = ResolveOfficialExe(officialExeConfigured, gameFolders);
        if (exe is not null && File.Exists(exe) && Path.GetDirectoryName(exe) is { } d && Directory.Exists(d)) return d;
        foreach (var g in gameFolders)
            if (!string.IsNullOrWhiteSpace(g) && Directory.Exists(g)) return Path.GetFullPath(g);
        return null;
    }

    public static string? ResolveOfficialExe(string? configured, IEnumerable<string> gameFolders)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured.Trim());
        foreach (var dir in gameFolders)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var p = Path.Combine(dir, OfficialExeName);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }
        return null;
    }
}

/// <summary>[2026-11-20] A cab the LM still counts: seat (if known), seconds since its last packet, seconds until the idle drop.</summary>
public sealed record LmCabLink(int? Seat, int QuietSeconds, int DropsInSeconds);

public sealed record LmStatus(LmMode Mode, LmState State, string Message, string? LanIp, int Cabs, IReadOnlyList<LmSeat> Seats, bool HubConnected, string? HubLm, double? HubRttMs, string? HubProblem = null, IReadOnlyList<CabLmStatus>? Instances = null);
public sealed record LmSeat(int Seat, string Label, string Cab, DateTime Since);

/// <summary>
/// The built-in stand-in LM (docs/AIO.md): one <see cref="RelayNode"/> from exvs2-lm-standin, either local-only
/// (no hub: the built-in LM answers, same seat protection) or relaying to a hub. Only one LM or relay per LAN IP: we
/// take the same per-IP lock as the standalone stand-in and relay, and we listen for another LM's announces before
/// starting; if one answers we stay off and say so. Switching mode stops the old node first (no restart needed).
/// </summary>
public sealed partial class LmModule : IAsyncDisposable
{
    private readonly string _dataDir;
    private readonly LogFeed _log;
    private readonly SemaphoreSlim _switch = new(1, 1);
    private RelayNode? _node;
    /// <summary>[2026-12-09] Windows timer / power-throttling request held while this LM runs (see <see cref="LmTimerBoost"/>).</summary>
    private IDisposable? _boost;
    private FileStream? _lock;
    private LmSettings _settings = new();
    private volatile LmState _state = LmState.Off;
    private volatile string _message = "Not started.";
    private IPAddress? _lan;
    private int _otherLmSeen;

    private int _watchLan;
    private CancellationTokenSource? _lanCts;

    /// <summary>Tests: ports, discovery, and LAN-address inputs.</summary>
    public ushort DiscoveryPort { get; init; } = 49000;
    public ushort SessionPort { get; init; } = 48000;
    public bool Discovery { get; init; } = true;
    public Func<IReadOnlyList<LmLanCandidate>> Adapters { get; init; } = LmLanPick.Enumerate;
    /// <summary>Cab and LM IPs from configured game folders. The Client sets this to read those folders.</summary>
    public Func<IReadOnlyList<LmFolderLan>> Folders { get; set; } = () => Array.Empty<LmFolderLan>();
    /// <summary>The last LAN pick (with any lmnfig.ini disagreement), for the Status / Cabs banner.</summary>
    public LmLanPickResult? LastPick { get; private set; }
    public string LockDir { get; init; } = Path.GetTempPath();
    /// <summary>This relay's id on the hub when settings leave Relay ID blank (defaults to this PC's name).</summary>
    public string RelayId { get; init; } = Environment.MachineName;
    /// <summary>Game folder paths, used to find vsac29_Release_LM.exe when OfficialExePath is empty.</summary>
    public Func<IReadOnlyList<string>> OfficialFolders { get; set; } = () => Array.Empty<string>();
    /// <summary>Tests replace this to avoid launching a real exe.</summary>
    public ILmExeHost ExeHost { get; init; } = new LmExeHost();
    /// <summary>[2026-12-03] Single IP: the discovery port the stand-in listens on under Wine/Proton (the hook's LmDiscoveryAltPort). Tests set a free port.</summary>
    public ushort SingleIpAltPort { get; set; } = Exvs2.CardServer.Local.Net.SingleIpShare.AltPort;
    /// <summary>[2026-12-03] Tests: pretend to be Windows (true) or Linux (false). Null = this OS.</summary>
    public bool? WindowsHostOverride { get; set; }
    /// <summary>[2026-12-03] True when the running stand-in shares its address with a listed cab (single IP).</summary>
    public bool SharesCabAddress { get; private set; }

    /// <summary>True when <paramref name="lan"/> is the one listed cab's own address on this PC's network (single IP: the cab and the LM share it).
    /// Only for exactly one cab: with several cabs each one needs its own address, and the LM never takes one of theirs.</summary>
    /// <summary>
    /// [2026-12-05] Names went blank after a loss: with the hook's never-ending free play on, the cab plays on without reading the
    /// card again, but the LM's leave message told every cab to wipe that player's name. When a Play-ticked game folder has that
    /// hook patch on, the stand-in keeps the name (LmBootSettings.KeepNamesOnLeave). An operator value in the LM settings wins.
    /// Returns the settings to send (null = the captured template).
    /// </summary>
    public static Exvs2LmStandin.Lm.LmBootSettings? WithKeepNames(Exvs2LmStandin.Lm.LmBootSettings? boot, IReadOnlyList<LmFolderLan> folders)
    {
        if (boot?.KeepNamesOnLeave is null && folders.Any(f => f.Play && f.KeepsPlaying))
        {
            boot = boot?.Clone() ?? new Exvs2LmStandin.Lm.LmBootSettings();
            boot.KeepNamesOnLeave = true;
        }
        return boot is { IsEmpty: false } ? boot : null;
    }

    public static bool IsSharedCabAddress(IPAddress lan, IReadOnlyList<LmFolderLan> folders, bool windows = false)
    {
        if (IPAddress.IsLoopback(lan)) return false;
        // [2026-12-04] Only the folders ticked to launch with Play count (none ticked means none count; an unticked cab is not a second cab here).
        var play = folders.Where(f => f.Play).ToList();
        var cabs = play.Select(f => LmLanPick.ParseV4(f.PcbIp)).OfType<IPAddress>().ToList();
        if (cabs.Count == 1) return cabs[0].Equals(lan);
        // [2026-12-05] Several cabs on Windows: the LM shares the address of the one cab that uses it; the others have their own.
        return windows && LmLanPick.SharesWithOneCab(lan, play, true);
    }

    /// <summary>The last RelayOptions passed to RelayNode (tests).</summary>
    public RelayOptions? LastRelayOptions { get; private set; }
    /// <summary>Last Official/Lite exe path this module started or attached to.</summary>
    public string? LastExePath { get; private set; }
    /// <summary>When Official/Lite last reached Running (for the LM-to-cab delay).</summary>
    public DateTimeOffset? ExeReadyAt { get; private set; }
    private int? _exePid;

    /// <summary>[EXV-51] Watch a replay: the svd1 body the built-in LM offers to a cab that boots (ULG 24 role 2), or null
    /// for the normal LM. In memory only. A restart of the built-in LM (for example when it follows the cabs' LM address)
    /// keeps it, because every start reads this field.</summary>
    public byte[]? WatchReplayBody { get; private set; }

    /// <summary>[2026-11-24] The last replay the built-in LM received (saved or not), for status.</summary>
    public Exvs2LmStandin.Replays.ReplaySaveResult? LastReplay { get; private set; }

    /// <summary>[2026-11-24] The game folder the built-in LM saves replays into, or null (off / no folder).</summary>
    public string? ReplayFolderFor(LmSettings? s = null)
    {
        s ??= _settings;
        if (!s.SaveReplays) return null;
        IReadOnlyList<string> dirs;
        try { dirs = OfficialFolders() ?? Array.Empty<string>(); } catch { dirs = Array.Empty<string>(); }
        return LmSettings.ResolveReplayFolder(s.ReplayFolder, s.OfficialExePath, dirs);
    }

    /// <summary>Resolved Official LM exe from settings or the first game folder that has vsac29_Release_LM.exe.</summary>
    public string? ResolveOfficialExe(LmSettings? s = null)
    {
        IReadOnlyList<string> dirs;
        try { dirs = OfficialFolders() ?? Array.Empty<string>(); } catch { dirs = Array.Empty<string>(); }
        var path = LmSettings.ResolveOfficialExe((s ?? _settings).OfficialExePath, dirs);
        return path is { Length: > 0 } && File.Exists(path) ? path : path;
    }
    /// <summary>Tests: the hub's LM listing. Default: one short authenticated connection to the hub (RelayNode.ListLmsAsync).</summary>
    public Func<LmSettings, CancellationToken, Task<IReadOnlyList<LmListing>>>? HubLister { get; init; }
    /// <summary>How long a hub listing is reused (the seat map polls; seat protection reads the last one).</summary>
    public TimeSpan HubCacheFor { get; init; } = TimeSpan.FromSeconds(5);
    private (DateTime At, IReadOnlyList<LmListing> List, LmListing? Lm, bool Ok, string? Message)? _hub;
    private readonly SemaphoreSlim _hubGate = new(1, 1);

    public event Action? Changed;

    public LmModule(string dataDir, LogFeed log) { _dataDir = dataDir; _log = log; }

    /// <summary>[2026-11-27] When a new address appears on this PC (the operator added the LM's second IPv4), auto-pick
    /// again. FollowLmIniAsync already restarts the built-in LM only while no cab is connected.</summary>
    public void WatchLanChanges()
    {
        if (Interlocked.Exchange(ref _watchLan, 1) == 1) return;
        try
        {
            NetworkChange.NetworkAddressChanged += OnLanChanged;
            NetworkChange.NetworkAvailabilityChanged += OnLanAvailability;
        }
        catch (Exception) { Interlocked.Exchange(ref _watchLan, 0); }
    }

    private void OnLanAvailability(object? sender, NetworkAvailabilityEventArgs e) => OnLanChanged(sender, e);
    private void OnLanChanged(object? sender, EventArgs e)
    {
        try
        {
            var next = new CancellationTokenSource();
            var prev = Interlocked.Exchange(ref _lanCts, next);
            try { prev?.Cancel(); prev?.Dispose(); } catch { }
            _ = FollowLanAfterAsync(next);
        }
        catch { }
    }

    private async Task FollowLanAfterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(1000, cts.Token).ConfigureAwait(false);
            await FollowLmIniAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void StopLanWatch()
    {
        if (Interlocked.Exchange(ref _watchLan, 0) == 1)
        {
            try
            {
                NetworkChange.NetworkAddressChanged -= OnLanChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnLanAvailability;
            }
            catch { }
        }
        try { _lanCts?.Cancel(); _lanCts?.Dispose(); } catch { }
        _lanCts = null;
    }

    public LmSettings Settings => _settings.Clone();
    public RelayNode? Node => _node;

    /// <summary>[2026-11-20 card sign-in] The card's 32-byte owner key by its public uid (from the card store), or null.</summary>
    public Func<string, byte[]?>? CardKeyFor { get; set; }
    /// <summary>[2026-11-20 card sign-in] HTTP for POST /hub/pass (tests swap it).</summary>
    public HttpClient PassHttp { get; set; } = Exvs2.CardServer.Core.Matchmaking.MmHttp.Client(Exvs2.CardServer.Core.Matchmaking.MmHttp.Signed(Exvs2.CardServer.Core.Matchmaking.MmHttp.Handler(), 64 * 1024), TimeSpan.FromSeconds(10), maxReply: 64 * 1024);
    private (string Key, string Pass, long Exp)? _passCache;

    /// <summary>[2026-12-16 partner store] Drop the cached hub pass, so the next connection gets a fresh one (a pass for a
    /// paired card names the pair's store).</summary>
    public void ForgetPass() => _passCache = null;

    /// <summary>[2026-11-20 card sign-in] Card key + a fresh pass from the issuing matchmaker (reused until 2 minutes
    /// before it expires, so quick reconnects don't hit the matchmaker's rate limit). Never logs the pass.</summary>
    public async Task<CardCredential> CardCredentialAsync(LmSettings s, CancellationToken ct)
    {
        var uid = (s.HubCardUid ?? "").Trim();
        if (uid.Length == 0) throw new TunnelAuthException("no card chosen for card sign-in (Settings → LM, save again while signed in with your card)");
        var ownerKey = CardKeyFor?.Invoke(uid) ?? throw new TunnelAuthException("the card chosen for card sign-in isn't on this Client any more");
        var key = CardSignin.CardKey(ownerKey);
        var url = LmSettings.NormalizePassUrl(s.HubPassUrl) ?? throw new TunnelAuthException("no matchmaker set for hub passes");
        var cacheKey = uid + "|" + url;
        var now = DateTimeOffset.UtcNow;
        if (_passCache is { } pc && pc.Key == cacheKey && pc.Exp - 120 > now.ToUnixTimeSeconds())
            return new CardCredential { CardKey = key, Pass = pc.Pass, HubKeyPin = string.IsNullOrWhiteSpace(s.HubKey) ? null : s.HubKey.Trim() };
        var req = CardSignin.MakeRequest(key, now);
        using var res = await PassHttp.PostAsync(url + "/hub/pass", JsonContent.Create(req), ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        string? pass = null, err = null; long exp = 0;
        try
        {
            using var doc = JsonDocument.Parse(text.Length > 8192 ? "{}" : text);
            if (doc.RootElement.TryGetProperty("pass", out var p) && p.ValueKind == JsonValueKind.String) pass = p.GetString();
            if (doc.RootElement.TryGetProperty("exp", out var e) && e.ValueKind == JsonValueKind.Number) exp = e.GetInt64();
            if (doc.RootElement.TryGetProperty("error", out var r) && r.ValueKind == JsonValueKind.String) err = r.GetString();
        }
        catch (JsonException) { }
        if (!res.IsSuccessStatusCode || pass is null)
            throw new TunnelAuthException((int)res.StatusCode == 404 ? "the matchmaker doesn't sign hub passes (card sign-in is off there)"
                : "the matchmaker refused a hub pass" + (err is { Length: > 0 } ? ": " + TunnelConnection.Safe(err, 160) : $" ({(int)res.StatusCode})"));
        _passCache = (cacheKey, pass, exp);
        return new CardCredential { CardKey = key, Pass = pass, HubKeyPin = string.IsNullOrWhiteSpace(s.HubKey) ? null : s.HubKey.Trim() };
    }

    /// <summary>[2026-11-20] This relay's name on the hub (with card sign-in the hub adds "#" and the card's tag).</summary>
    private string OwnHubName() => TunnelConnection.Safe(_node?.HubRelayName ?? EffectiveRelayId());
    public string TokenFile => Path.Combine(_dataDir, "relay.token");
    public bool RelayTokenSet => File.Exists(TokenFile) && new FileInfo(TokenFile).Length > 0;
    /// <summary>Only to tell "the token was pasted as the hub host" apart; never logged or returned.</summary>
    public string? ReadRelayTokenForCheck() { try { return RelayTokenSet ? SecretFiles.ReadText(TokenFile) : null; } catch (IOException) { return null; } }
    public string CodeFile => Path.Combine(_dataDir, "lm.code");
    public bool LmCodeSet => File.Exists(CodeFile) && new FileInfo(CodeFile).Length > 0;
    public string EffectiveRelayId(LmSettings? s = null)
    {
        var id = (s ?? _settings).RelayId?.Trim();
        return string.IsNullOrWhiteSpace(id) ? (string.IsNullOrWhiteSpace(RelayId) ? Environment.MachineName : RelayId) : id;
    }
    private string? ReadLmCode() => LmCodeSet ? SecretFiles.ReadText(CodeFile) : null;

    public LmStatus Status()
    {
        if (_settings.OneLmPerCab && _fleet.Count > 0) return FleetStatus();
        var n = _node;
        var seats = n?.TakenSeats.Select(s => new LmSeat(s.Seat, SeatLabel(s.Seat), s.Cab.Address.ToString(), s.SinceUtc)).ToList() ?? new List<LmSeat>();
        return new LmStatus(_settings.Mode, _state, _message, _lan?.ToString(), n?.CabCount ?? 0, seats, n?.HubConnected ?? false, n?.JoinedLmName ?? n?.JoinedLm, n?.LastRttMs,
            HubProblemNow(n));
    }

    /// <summary>[2026-11-20] Cabs the LM still counts, with the idle-drop countdown (a closed cab stays counted until it).</summary>
    public IReadOnlyList<LmCabLink> CabLinks() => _fleet.Count > 0 ? _fleet.SelectMany(x => x.Lm.CabLinks()).ToList() :
        _node?.CabLinks().Select(c => new LmCabLink(c.Seat, (int)(c.QuietMs / 1000), (int)Math.Ceiling(c.DropsInMs / 1000.0))).ToList() ?? new List<LmCabLink>();

    public IReadOnlyList<int> TakenSeatNumbers() => _fleet.Count > 0 ? _fleet.SelectMany(x => x.Lm.TakenSeatNumbers()).Distinct().ToList() : _node?.TakenSeats.Select(x => x.Seat).ToList() ?? new List<int>();

    /// <summary>[2026-11-20] A cab's game process exited: free its seat now (no idle timeout, no idle hold) and tell the
    /// hub. <paramref name="cabIp"/> is the folder's config.ini IpAddress; when no holder of the seat has that IP, a holder
    /// that has already gone quiet (no packets for <paramref name="quietMs"/>) is freed instead, since a running cab sends
    /// 60 times a second. A seat held by a cab that is still sending is never touched. Returns the seats freed.</summary>
    public int ReleaseClosedCab(int seat, string? cabIp, long quietMs = 700, bool anyQuietHolder = true)
    {
        if (_fleet.Count > 0) return _fleet.Where(x => x.CabIp == cabIp).Sum(x => x.Lm.ReleaseClosedCab(seat, cabIp, quietMs, anyQuietHolder));
        var n = _node;
        if (n is null || seat is < 1 or > 16) return 0;
        var freed = 0;
        // only a holder that has stopped sending: a cab that still sends is running (maybe on another PC)
        bool Quiet() => n.CabLinks().Where(c => c.Seat == seat).All(c => c.QuietMs >= quietMs);
        if (!Quiet()) return 0;
        if (System.Net.IPAddress.TryParse(cabIp?.Trim(), out var ip)) freed = n.ReleaseSeat(seat, ip);
        if (freed == 0 && _lan is { } lan) freed = n.ReleaseSeat(seat, lan);   // cabs on this PC often come from its LAN address
        if (freed == 0 && anyQuietHolder && n.TakenSeats.Any(x => x.Seat == seat))
        {
            var links = n.CabLinks().Where(c => c.Seat == seat).ToList();
            if (links.All(c => c.QuietMs >= quietMs)) freed = n.ReleaseSeat(seat);
        }
        if (freed > 0) { _log.Info("lm", $"{SeatLabel(seat)} is free: its cab closed."); Changed?.Invoke(); }
        return freed;
    }

    /// <summary>[2026-11-20 item 8] Seat map sweep: seats still shown taken for a cab folder of this PC whose game is not
    /// running and whose link has gone quiet (a cab closed while the Client wasn't watching, or the idle hold). Freed only
    /// when the holder is that folder's IP or this PC's LAN address.</summary>
    public int SweepClosedSeats(IEnumerable<(int Seat, string? Ip)> closedFolders)
    {
        var taken = TakenSeatNumbers();
        var freed = 0;
        foreach (var (seat, ip) in closedFolders)
            if (taken.Contains(seat)) freed += ReleaseClosedCab(seat, ip, quietMs: 2000, anyQuietHolder: false);
        return freed;
    }

    /// <summary>Seconds the LM waits after a cab's last packet before it lets the cab go (Settings: idle timeout).</summary>
    public int IdleSeconds => _settings.IdleSeconds is >= 1 and <= 3600 ? _settings.IdleSeconds : 120;

    /// <summary>
    /// [2026-11-19] The seat map: 16 seats, taken or free, from this PC's seat guard and (relay mode) the hub LM's
    /// listing, so seats other homes hold on a shared hub LM show as taken. Never throws; a hub that doesn't answer is
    /// reported in <see cref="LmSeatMap.HubMessage"/> and the local seats are still shown. No codes or IPs leave here
    /// except <see cref="LmSeatSlot.CabIp"/>, which callers must not send to a page.
    /// </summary>
    public async Task<LmSeatMap> SeatMapAsync(CancellationToken ct = default)
    {
        if (_fleet.Count > 0) return await FleetSeatMapAsync(ct);
        var st = Status();
        var n = _node;
        var local = n?.TakenSeats.Select(x => (x.Seat, x.Cab.Address.ToString(), x.SinceUtc)).ToList() ?? new();
        LmListing? lm = null; bool? ok = null; string? msg = null;
        if (st.Mode == LmMode.Relay && st.State == LmState.Running)
        {
            (lm, ok, msg) = await HubListingAsync(n?.JoinedLm, ct);
        }
        var seats = LmSeatMapBuilder.Build(local, lm, OwnHubName());
        IReadOnlyList<HubLmView>? hubLms = null;
        if (st.Mode == LmMode.Relay)
        {
            var (list, _, listOk, listMsg) = await HubListAsync(n?.JoinedLm, ct);
            if (listOk == true || (list != null && list.Count > 0))
                hubLms = Views(list ?? Array.Empty<LmListing>(), n?.JoinedLm ?? n?.JoinedLmName, local);
            else if (msg is null) msg = listMsg;
        }
        return new LmSeatMap(st.Mode, st.State, lm?.Id ?? (st.Mode == LmMode.Local ? "local" : st.HubLm), lm?.Name ?? (st.Mode == LmMode.Local ? "Built-in LM" : st.HubLm),
            lm?.Shared ?? false, ok, msg, seats, lm?.MaxCabs ?? LmSeatMap.SeatCount, hubLms);
    }

    internal static bool SameHub(LmSettings a, LmSettings b) =>
        string.Equals((a.HubHost ?? "").Trim(), (b.HubHost ?? "").Trim(), StringComparison.OrdinalIgnoreCase) && a.HubPort == b.HubPort;

    /// <summary>Every public LM the hub lists (even if this relay could not join <c>s.Lm</c>). Optional host/port/token
    /// overrides let Setup/Settings preview unsaved values; an empty token uses the saved one.</summary>
    public async Task<(bool Ok, string? Message, IReadOnlyList<HubLmView> Lms)> ListHubLmsAsync(CancellationToken ct = default,
        string? hostOverride = null, int? portOverride = null, string? tokenOverride = null, LmSettings? cardOverride = null)
    {
        var s = _settings.Clone();
        if (!string.IsNullOrWhiteSpace(hostOverride)) s.HubHost = hostOverride.Trim();
        if (portOverride is int p && p is > 0 and <= 65535) s.HubPort = p;
        if (string.IsNullOrWhiteSpace(s.HubHost)) return (false, "Relay needs the hub's address.", Array.Empty<HubLmView>());
        // [2026-11-20 card sign-in] preview or saved card sign-in: no token involved
        if (cardOverride is { CardSignin: true } || (cardOverride is null && string.IsNullOrWhiteSpace(tokenOverride) && s.CardSignin))
        {
            if (cardOverride is { } co) { s.HubAuth = "card"; s.HubPassUrl = co.HubPassUrl; s.HubKey = co.HubKey; s.HubCardUid = co.HubCardUid; }
            if (LmSettings.HubHostProblem(s.HubHost) is { } hb) return (false, hb, Array.Empty<HubLmView>());
            if (cardOverride is null && hostOverride is null && portOverride is null)
            {
                var (cl, _, cok, cmsg) = await HubListAsync(_node?.JoinedLm, ct);
                if (cok != true && (cl is null || cl.Count == 0)) return (false, cmsg ?? "The hub didn't list any LMs.", Array.Empty<HubLmView>());
                return (true, cl.Count == 0 ? "The hub listed no public LMs." : null, Views(cl, _node?.JoinedLm ?? _node?.JoinedLmName, LocalSeats()));
            }
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var cred = await CardCredentialAsync(s, cts.Token);
                var list = await RelayNode.ListLmsAsync(s.HubHost.Trim(), s.HubPort, EffectiveRelayId(s), cred, cts.Token, only: null);
                return (true, list.Count == 0 ? "The hub listed no public LMs." : null, Views(list, _node?.JoinedLm ?? _node?.JoinedLmName, LocalSeats()));
            }
            catch (TunnelAuthException ex) { return (false, "Card sign-in: " + ex.Message + ".", Array.Empty<HubLmView>()); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return (false, "The hub didn't answer the LM list (" + ex.GetType().Name + ").", Array.Empty<HubLmView>());
            }
        }
        if (LmSettings.HubHostProblem(s.HubHost, string.IsNullOrWhiteSpace(tokenOverride) ? ReadRelayTokenForCheck() : tokenOverride) is { } hostBad) return (false, hostBad, Array.Empty<HubLmView>());
        // [2026-11-24 security audit L2] the saved token is only ever shown to the saved hub: a preview of another
        // address must bring its own token (else any address typed here would get a handshake made with ours)
        var otherHub = !SameHub(s, _settings);
        if (string.IsNullOrWhiteSpace(tokenOverride) && otherHub && RelayTokenSet)
            return (false, "Enter that hub's token to list its LMs (the saved token is only used with the saved hub).", Array.Empty<HubLmView>());
        var token = !string.IsNullOrWhiteSpace(tokenOverride) ? tokenOverride.Trim() : RelayTokenSet ? SecretFiles.ReadText(TokenFile) : null;
        if (string.IsNullOrWhiteSpace(token)) return (false, "Relay needs the hub's token. Ask your hub operator for it.", Array.Empty<HubLmView>());

        var useCache = hostOverride is null && portOverride is null && tokenOverride is null;
        if (useCache)
        {
            var (list, _, ok, msg) = await HubListAsync(_node?.JoinedLm, ct);
            if (ok != true && (list is null || list.Count == 0)) return (false, msg ?? "The hub didn't list any LMs.", Array.Empty<HubLmView>());
            return (true, list.Count == 0 ? "The hub listed no public LMs." : null, Views(list, _node?.JoinedLm ?? _node?.JoinedLmName, LocalSeats()));
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var bytes = TunnelCrypto.TokenBytes(token);
            var list = await RelayNode.ListLmsAsync(s.HubHost.Trim(), s.HubPort, EffectiveRelayId(s), bytes, cts.Token, only: null);
            return (true, list.Count == 0 ? "The hub listed no public LMs." : null, Views(list, _node?.JoinedLm ?? _node?.JoinedLmName, LocalSeats()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "The hub didn't answer the LM list (" + ex.GetType().Name + ").", Array.Empty<HubLmView>());
        }
    }

    private List<(int Seat, string CabIp, DateTime SinceUtc)> LocalSeats() =>
        _node?.TakenSeats.Select(x => (x.Seat, x.Cab.Address.ToString(), x.SinceUtc)).ToList() ?? new();

    private IReadOnlyList<HubLmView> Views(IReadOnlyList<LmListing> list, string? joined, IReadOnlyList<(int Seat, string CabIp, DateTime SinceUtc)> local)
    {
        var own = OwnHubName();
        var joinId = joined is { Length: > 0 } ? joined : (string.IsNullOrWhiteSpace(_settings.Lm) ? null : _settings.Lm.Trim());
        return list.Select(l =>
        {
            var isJoined = joinId is { Length: > 0 } && (string.Equals(l.Id, joinId, StringComparison.OrdinalIgnoreCase) || string.Equals(l.Name, joinId, StringComparison.OrdinalIgnoreCase));
            var seats = LmSeatMapBuilder.Build(isJoined ? local : Array.Empty<(int, string, DateTime)>(), l, own);
            return new HubLmView(l.Id, l.Name, l.Description ?? "", l.Cabs, l.SeatsFree, l.MaxCabs, l.Shared, l.IsDefault, isJoined, seats);
        }).ToList();
    }

    /// <summary>Seats other homes hold on a shared hub LM, from the last listing (seat protection; no network call).</summary>
    public IReadOnlyList<int> HubBlockedSeats()
    {
        if (_hub is not { Lm: { } lm } || _settings.Mode != LmMode.Relay || _node is null) return Array.Empty<int>();
        return LmSeatMapBuilder.Build(Array.Empty<(int, string, DateTime)>(), lm, OwnHubName())
            .Where(x => x.Blocks && x.Seat is not null).Select(x => x.Seat!.Value).ToList();
    }

    private async Task<(LmListing?, bool?, string?)> HubListingAsync(string? joined, CancellationToken ct)
    {
        var (list, lm, ok, msg) = await HubListAsync(joined, ct);
        return (lm, ok, msg);
    }

    private async Task<(IReadOnlyList<LmListing> List, LmListing? Lm, bool Ok, string? Message)> HubListAsync(string? joined, CancellationToken ct)
    {
        await _hubGate.WaitAsync(ct);
        try
        {
            if (_hub is { } h && DateTime.UtcNow - h.At < HubCacheFor) return (h.List, h.Lm, h.Ok, h.Message);
            var s = _settings.Clone();
            IReadOnlyList<LmListing> list = Array.Empty<LmListing>();
            LmListing? lm = null; bool ok; string? msg = null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                // always the full public list (only: null): a refused or typo'd LM name must not hide the others.
                list = HubLister is { } f ? await f(s, cts.Token) : await DefaultListAsync(s, cts.Token);
                var configured = string.IsNullOrWhiteSpace(s.Lm) ? null : s.Lm.Trim();
                lm = LmSeatMapBuilder.Pick(list, joined, configured);
                ok = true;
                bool Listed(string? name) => name is { Length: > 0 } && list.Any(l =>
                    string.Equals(l.Id, name, StringComparison.OrdinalIgnoreCase) || string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
                if (lm is null) msg = list.Count == 0
                    ? "The hub listed no public LMs, so only this PC's seats are shown."
                    : "The hub didn't list the LM this relay joined, so only this PC's seats are shown. Pick one of the LMs listed below, or set LM name on the hub in Settings.";
                else if (configured is { Length: > 0 } && !Listed(configured) && !Listed(joined))
                    msg = "The hub didn't list the LM name configured in Settings (\"" + configured + "\"). Pick one of the LMs listed below, or leave LM name on the hub blank for the hub default.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                ok = false;
                msg = "The hub didn't answer the seat list (" + ex.GetType().Name + "), so only this PC's seats are shown.";
            }
            _hub = (DateTime.UtcNow, list, lm, ok, msg);
            return (list, lm, ok, msg);
        }
        finally { _hubGate.Release(); }
    }

    private async Task<IReadOnlyList<LmListing>> DefaultListAsync(LmSettings s, CancellationToken ct)
    {
        if (s.CardSignin) return await RelayNode.ListLmsAsync(s.HubHost.Trim(), s.HubPort, EffectiveRelayId(s), await CardCredentialAsync(s, ct), ct, only: null);
        var token = TunnelCrypto.TokenBytes(SecretFiles.ReadText(TokenFile) ?? "");
        return await RelayNode.ListLmsAsync(s.HubHost.Trim(), s.HubPort, EffectiveRelayId(s), token, ct, only: null);
    }

    /// <summary>"Seat 1 · PCB_00": the TERMINAL No. and the game's window title (zero-based).</summary>
    public static string SeatLabel(int seat) => $"Seat {seat} · PCB_{seat - 1:00}";

    public void SetRelayToken(string token)
    {
        Directory.CreateDirectory(_dataDir);
        SecretFiles.WriteText(TokenFile, token.Trim());
        _log.Info("lm", "relay token saved (value not shown)");
    }

    /// <summary>Writes or clears data/lm.code. The value is never logged.</summary>
    public void SetLmCode(string? code)
    {
        Directory.CreateDirectory(_dataDir);
        if (string.IsNullOrWhiteSpace(code))
        {
            SecretFiles.Delete(CodeFile);
            _log.Info("lm", "private LM join code cleared");
            return;
        }
        SecretFiles.WriteText(CodeFile, code.Trim());
        _log.Info("lm", "private LM join code saved (value not shown)");
    }

    private static readonly System.Text.RegularExpressions.Regex Ipv4 = new(@"\b(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    /// <summary>[2026-11-19] Log text without IPv4 addresses (the status line on the page still shows the LM IP cabs need).</summary>
    public static string NoAddresses(string text) => Ipv4.Replace(text, "(address hidden)");

    /// <summary>[2026-11-20] What the live log may show: no IPv4 addresses, and never the hub host or the relay token
    /// (a token pasted into the Hub host box was printed in the log before).</summary>
    internal string Scrub(string text) => ScrubText(text, _settings.HubHost, ReadRelayTokenForCheck());

    public static string ScrubText(string text, string? hubHost, string? token)
    {
        var t = text ?? "";
        if (token is { Length: >= 8 }) t = t.Replace(token, "(token hidden)", StringComparison.Ordinal);
        if ((hubHost ?? "").Trim() is { Length: >= 3 } h) t = t.Replace(h, "(hub)", StringComparison.OrdinalIgnoreCase);
        return NoAddresses(t);
    }

    private volatile string? _hubProblem;

    /// <summary>[2026-11-19] Why Relay mode isn't connected, for the red LM card; null when not Relay or connected.</summary>
    private string? HubProblemNow(RelayNode? n)
    {
        if (_settings.Mode != LmMode.Relay) return null;
        if (string.IsNullOrWhiteSpace(_settings.HubHost)) return "Relay not connected: no hub address";
        if (!_settings.CardSignin && !RelayTokenSet) return "Relay not connected: no token";
        if (n is null) return _state == LmState.Running ? null : "Relay not connected";
        if (n.HubConnected) return null;
        return _hubProblem ?? "Relay not connected: connecting to the hub…";
    }

    /// <summary>[2026-11-19] Sorts a relay warning into a short reason. Never includes the token.</summary>
    internal static string? HubProblemFrom(string warn)
    {
        // [2026-11-20 card sign-in] the hub's or the matchmaker's own reason, shortened (never a pass or a key)
        static string Why(string w, string marker) { var i = w.IndexOf(marker, StringComparison.OrdinalIgnoreCase); var t = i < 0 ? "" : w[(i + marker.Length)..].Trim(' ', ':', ';'); var j = t.IndexOf(';'); if (j >= 0) t = t[..j]; return t.Length > 90 ? t[..90] + "…" : t; }
        if (warn.Contains("hub refused the card", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: hub refused the card (" + Why(warn, "hub refused the card") + ")";
        if (warn.Contains("refused a hub pass", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: no hub pass (" + Why(warn, "refused a hub pass") + ")";
        if (warn.Contains("doesn't sign hub passes", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: that server doesn't offer card sign-in";
        if (warn.Contains("key doesn't match", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: the hub's key doesn't match the master list";
        if (warn.Contains("with card sign-in", StringComparison.OrdinalIgnoreCase) || warn.Contains("may not offer card sign-in", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: that hub doesn't offer card sign-in";
        if (warn.Contains("card sign-in", StringComparison.OrdinalIgnoreCase) && warn.Contains("no card", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: no card chosen for card sign-in";
        if (warn.Contains("rejected the relay token", StringComparison.OrdinalIgnoreCase) || warn.Contains("could not prove it knows the token", StringComparison.OrdinalIgnoreCase)
            || warn.Contains("failed au", StringComparison.OrdinalIgnoreCase))
            return "Relay not connected: hub refused token";
        if (warn.StartsWith("hub refused LM", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: hub refused the LM name";
        if (warn.Contains("not an LM relay hub", StringComparison.OrdinalIgnoreCase)) return "Relay not connected: that address isn't a relay hub";
        if (warn.StartsWith("hub ", StringComparison.OrdinalIgnoreCase) && (warn.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || warn.Contains("connection closed", StringComparison.OrdinalIgnoreCase) || warn.Contains("stopped answering", StringComparison.OrdinalIgnoreCase)))
            return "Relay not connected: hub unreachable";
        return null;
    }

    private void Set(LmState s, string msg, string level = "info")
    {
        _state = s; _message = msg;
        _log.Add(level, "lm", NoAddresses(msg));
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Stop whatever runs and start <paramref name="s"/>. Never throws; the outcome is in <see cref="Status"/>.</summary>
    /// <summary>[2026-11-20] The LM IP follows the cabs' lmnfig.ini: after a game folder is added (or its lmnfig.ini changed),
    /// pick again in auto mode. When the pick moves (e.g. it had to use this PC's primary address because no folder was
    /// listed yet, and lmnfig.ini names a second address) the built-in LM restarts on it, but only while no cab is connected;
    /// otherwise it logs what to do. Returns the address it should use now, or null when nothing changes.</summary>
    public async Task<string?> FollowLmIniAsync(CancellationToken ct = default)
    {
        var s = _settings.Clone();
        if (s.OneLmPerCab) return null; // per-cab bindings are explicit; lmnfig.ini configures the real LM, not cab discovery
        // [2026-12-08] Also with a saved LM address (not only Auto): the pick ignores a saved address this PC no longer has,
        // and a saved address that is still here is kept, so a fixed pick is never overridden.
        if (s.Mode is not (LmMode.Local or LmMode.Relay) || _state != LmState.Running) return null;
        IReadOnlyList<LmLanCandidate> adapters; IReadOnlyList<LmFolderLan> folders;
        try { adapters = Adapters() ?? Array.Empty<LmLanCandidate>(); folders = Folders() ?? Array.Empty<LmFolderLan>(); } catch { return null; }
        var pick = LmLanPick.Choose(s.LanIp, adapters, folders, WindowsHostOverride ?? OperatingSystem.IsWindows());
        if (pick.Address is null || pick.Address.Equals(_lan)) return null;
        if ((_node?.CabCount ?? 0) > 0)
        {
            _log.Warn("lm", $"The game folders' lmnfig.ini now point at another LM address ({pick.StatusWhy}). Restart the LM when the cabs are closed.");
            return null;
        }
        _log.Info("lm", $"LM address follows the game folders' lmnfig.ini now ({pick.StatusWhy}); restarting the LM on it.");
        await ApplyAsync(s, ct);
        return pick.Address.ToString();
    }

    public async Task ApplyAsync(LmSettings s, CancellationToken ct = default)
    {
        await _switch.WaitAsync(ct);
        try
        {
            await StopNodeAsync();
            _settings = s.Clone();
            LastRelayOptions = null;
            SharesCabAddress = false;
            LastExePath = null;
            ExeReadyAt = null;
            _hub = null;
            if (s.Mode == LmMode.Off) { Set(LmState.Off, "LM is off (set to Off). Another LM can run on this network."); return; }

            IReadOnlyList<LmLanCandidate> adapters;
            IReadOnlyList<LmFolderLan> folders;
            try { adapters = Adapters() ?? Array.Empty<LmLanCandidate>(); } catch { adapters = Array.Empty<LmLanCandidate>(); }
            try { folders = Folders() ?? Array.Empty<LmFolderLan>(); } catch { folders = Array.Empty<LmFolderLan>(); }
            if (s.Mode is LmMode.Official or LmMode.Lite or LmMode.Custom)
            {
                StartExternal(s, adapters, folders);
                return;
            }
            if (s.OneLmPerCab)
            {
                await StartFleetAsync(s, adapters, folders, ct);
                return;
            }
            var pick = LmLanPick.Choose(s.LanIp, adapters, folders, WindowsHostOverride ?? OperatingSystem.IsWindows());
            if (pick.WarnsCabCollision) _log.Warn("lm", LmLanPick.CabCollisionWarn);
            if (pick.Ignored is not null) _log.Warn("lm", pick.Ignored);
            LastPick = pick;
            // [2026-11-19] item 34: never pick silently when the folders disagree; name each folder's LM IP.
            if (pick.Disagree.Count > 0) _log.Warn("lm", LmLanPick.DisagreeWarn(pick.Disagree, pick.Address));
            if (pick.Address is null)
            {
                var level = pick.Message == LmLanPick.NeedsOwnIp || pick.Message.StartsWith(LmLanPick.NeedsOwnIp, StringComparison.Ordinal) ? "error" : "warn";
                Set(LmState.Error, pick.Message, level);
                return;
            }
            var lan = pick.Address;
            _lan = lan;

            try
            {
                _lock = new FileStream(Path.Combine(LockDir, Exvs2LmStandin.Cli.FriendlyText.InstanceLockName(lan.ToString()) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Set(LmState.Blocked, "Another stand-in LM or relay is already running on this PC's LM address (a separate window?). Close it, then press Start LM.", "warn");
                return;
            }

            // Tests inject free ports on the module. Use those when they differ from the production defaults;
            // otherwise use the operator's settings (or the same defaults).
            var discPort = DiscoveryPort != 49000 ? DiscoveryPort
                : (ushort)(s.DiscoveryPort is > 0 and <= 65535 ? s.DiscoveryPort : DiscoveryPort);
            var sessPort = SessionPort != 48000 ? SessionPort
                : (ushort)(s.SessionPort is >= 0 and <= 65535 ? s.SessionPort : SessionPort);
            if (s.IgnoreOtherLms)
                _log.Info("lm", "Other LMs on this network are ignored. The built-in LM will start even if another LM is announcing.");
            else if (s.DetectMs > 0 && Discovery)
            {
                Set(LmState.Checking, "Checking for another LM on this network…");
                var detectAt = System.Diagnostics.Stopwatch.StartNew();
                var other = await OtherLmAsync(lan, discPort, s.DetectMs, ct);
                if (other is not null)
                {
                    ReleaseLock();
                    Set(LmState.Blocked, $"Another LM answered after {detectAt.ElapsedMilliseconds} ms, so the built-in LM stays off (two LMs make cabs show 21-11). Close the other one and press Start LM, or keep using it.", "warn");
                    return;
                }
                _log.Info("lm", $"No other LM on this network after {detectAt.ElapsedMilliseconds} ms.");
            }

            byte[] token;
            if (s.Mode == LmMode.Relay)
            {
                if (string.IsNullOrWhiteSpace(s.HubHost)) { ReleaseLock(); Set(LmState.Error, "Relay mode needs a hub address (Settings → Stand-in LM).", "warn"); return; }
                if (LmSettings.HubHostProblem(s.HubHost, ReadRelayTokenForCheck()) is { } bad) { ReleaseLock(); Set(LmState.Error, bad + " (Settings → Stand-in LM)", "warn"); return; }
                if (s.CardSignin)
                {
                    if (LmSettings.PassUrlProblem(s.HubPassUrl) is { } pp) { ReleaseLock(); Set(LmState.Error, pp, "warn"); return; }
                    if (string.IsNullOrWhiteSpace(s.HubCardUid) || CardKeyFor?.Invoke(s.HubCardUid.Trim()) is null) { ReleaseLock(); Set(LmState.Error, "Card sign-in needs a card on this Client: sign in with your card, then save Settings → LM again.", "warn"); return; }
                    token = Array.Empty<byte>();
                }
                else
                {
                    if (!RelayTokenSet) { ReleaseLock(); Set(LmState.Error, "Relay mode needs the hub's relay token (Settings → Stand-in LM).", "warn"); return; }
                    token = TunnelCrypto.TokenBytes(SecretFiles.ReadText(TokenFile) ?? "");
                }
            }
            else token = RandomNumberGenerator.GetBytes(32);

            Interlocked.Exchange(ref _otherLmSeen, 0);
            _hubProblem = null;
            // [2026-12-03] Single IP without admin: the cab owns this address too. Windows: wildcard binds with reuse next to the
            // cab's. Wine/Proton: discovery on the alt port the hook copies to (the game's 49000 bind can't be shared there).
            var windowsHost = WindowsHostOverride ?? OperatingSystem.IsWindows();
            var shared = IsSharedCabAddress(lan, folders, windowsHost);
            ushort altPort = shared && Exvs2.CardServer.Local.Net.SingleIpShare.NeedsHookKey(windowsHost) && Discovery ? SingleIpAltPort : (ushort)0;
            var opts = new RelayOptions
            {
                LanIp = lan,
                SharedHost = shared,
                DiscoveryAltPort = altPort,
                HubHost = s.Mode == LmMode.Relay ? s.HubHost.Trim() : "",
                HubPort = s.HubPort,
                RelayId = EffectiveRelayId(s),
                Token = token,
                CardAuth = s.Mode == LmMode.Relay && s.CardSignin ? (ct2 => CardCredentialAsync(s, ct2)) : null,
                Lm = string.IsNullOrWhiteSpace(s.Lm) ? null : s.Lm.Trim(),
                LmCode = s.Mode == LmMode.Relay ? ReadLmCode() : null,
                DiscoveryPort = discPort,
                SessionPort = sessPort,
                Discovery = Discovery,
                Seats = s.Seats is >= 1 and <= 16 ? s.Seats : 16,
                Group = s.Group,
                AnnounceToAllowedCabsOnly = s.IsPerCabMember,
                IdleSeconds = s.IdleSeconds is >= 1 and <= 3600 ? s.IdleSeconds : 120,
                IdleHoldMs = s.IdleHoldSeconds is >= 0 and <= 600 ? s.IdleHoldSeconds * 1000 : 60_000,
                AnnounceIntervalMs = s.AnnounceIntervalMs is >= 0 and <= 600_000 ? s.AnnounceIntervalMs : 5000,
                JoinRetryMs = s.JoinRetrySeconds is >= 1 and <= 600 ? s.JoinRetrySeconds * 1000 : 30_000,
                DeadAfterMs = s.DeadAfterSeconds is >= 1 and <= 600 ? s.DeadAfterSeconds * 1000 : 15_000,
                HubLocalAddress = !string.IsNullOrWhiteSpace(s.HubBindIp) && IPAddress.TryParse(s.HubBindIp.Trim(), out var bind) ? bind : null,
                LocalFallback = s.LocalFallback,
                ReplayFolder = ReplayFolderFor(s),
                ReplayBackupDir = Path.Combine(_dataDir, "replay-list-backups"),
                TrafficLogDir = s.TrafficLog ? Path.Combine(_dataDir, "logs") : null,
                ReplayRejectDir = Path.Combine(_dataDir, "replay-rejected"),
                ReplaySaved = r => { LastReplay = r; try { Changed?.Invoke(); } catch { } },
                // [EXV-51] Watch a replay: offer this one replay to a cab that boots (null = normal LM).
                WatchReplayBody = WatchReplayBody,
                LmSettings = WithKeepNames(s.BootSettings, folders),
                SeatConflict = string.Equals(s.SeatConflict, "replace", StringComparison.OrdinalIgnoreCase) ? SeatConflictPolicy.Replace : SeatConflictPolicy.Keep,
                AllowedCabs = (s.AllowCabs is { Count: > 0 } list) ? new CabAllowList(list.Select(IPAddress.Parse)) : new CabAllowList(),
                Info = m => { _log.Info("lm", Scrub(m)); if (m.StartsWith("connected to", StringComparison.Ordinal) && m.Contains("hub", StringComparison.Ordinal)) _hubProblem = null; },
                Warn = m => { _log.Warn("lm", Scrub(m)); if (HubProblemFrom(m) is { } hp) { _hubProblem = hp; try { Changed?.Invoke(); } catch { } } if (m.Contains("another LM", StringComparison.Ordinal)) Interlocked.Exchange(ref _otherLmSeen, 1); },
                Debug = m => _log.Debug("lm", Scrub(m)),
            };
            LastRelayOptions = opts;
            _log.Info("lm", opts.ReplayFolder is { } rf ? $"Replays from cabs are saved in {Path.Combine(rf, "29", "replay_store")}."
                : s.SaveReplays ? "Replays from cabs are not saved: no game folder to save them in (Settings → LM → Replay folder)." : "Replays from cabs are not saved (turned off).");
            _log.Info("lm", "LM settings sent at cab boot: " + (opts.LmSettings ?? new Exvs2LmStandin.Lm.LmBootSettings()).Summary()
                + (s.Mode == LmMode.Relay ? " (local fallback only; the hub's LM sends its own)" : ""));
            var node = new RelayNode(opts);
            try { node.Start(); }
            catch (SocketException ex)
            {
                await node.DisposeAsync();
                ReleaseLock();
                Set(LmState.Error, $"The stand-in LM couldn't open its network ports on {lan} ({ex.SocketErrorCode}). Is another LM program running? Close it and press Start LM.", "warn");
                return;
            }
            _node = node;
            _boost?.Dispose();
            _boost = LmTimerBoost.Shared.Acquire(m => _log.Info("lm", m));   // [2026-12-09] keep the link frames steady behind a fullscreen game
            SharesCabAddress = shared;
            _log.Info("lm", shared
                ? $"LM mode: shared address - one cab (ticked for Play) and the LM both use {lan}; discovery {(altPort != 0 ? "on port " + altPort + " (hook copy)" : "shared with the cab")}."
                : $"LM mode: separate address - the LM uses {lan}, not a cab's address.");
            var why = string.IsNullOrWhiteSpace(pick.StatusWhy) ? "" : $" Chosen because {pick.StatusWhy}.";
            var share = shared ? " It shares this PC's address with the cab." : "";
            var ignore = s.IgnoreOtherLms ? " Other LMs on this network are ignored." : "";
            Set(LmState.Running, s.Mode == LmMode.Relay
                ? $"Stand-in LM running on {lan}, relaying to the hub (port {s.HubPort}). Cabs use LM IP {lan}.{share}{why}{ignore}"
                : $"Stand-in LM running on {lan} (local). Cabs use LM IP {lan}.{share}{why}{ignore}");
        }
        finally { _switch.Release(); }
    }

    /// <summary>[EXV-51] Turns "watch a replay" on (a body) or off (null) on the built-in LM. Restarts the built-in LM so the
    /// new offer applies, unless the caller says not to. The caller checks first that no cab is running. Returns null when
    /// done, or a plain one-line reason when this LM can't offer replays (Off, or an external LM program).</summary>
    public async Task<string?> SetWatchReplayAsync(byte[]? body, bool restart = true, CancellationToken ct = default)
    {
        var mode = _settings.Mode;
        if (body is not null && mode is not (LmMode.Local or LmMode.Relay))
            return mode == LmMode.Off
                ? "The built-in stand-in LM is off. Start it on the Cabs page, then press Watch again."
                : "Watching a replay needs the built-in stand-in LM. The LM set on the Cabs page is another program.";
        var same = ReferenceEquals(WatchReplayBody, body);
        WatchReplayBody = body;
        foreach (var m in _fleet) m.Lm.WatchReplayBody = body;
        if (!restart || same) return null;
        if (_state == LmState.Running && mode is LmMode.Local or LmMode.Relay) await ApplyAsync(_settings.Clone(), ct);
        else foreach (var m in _fleet) if (m.Lm._state == LmState.Running) await m.Lm.ApplyAsync(m.Lm._settings.Clone(), ct);
        return null;
    }

    public async Task StopAsync()
    {
        await _switch.WaitAsync();
        try { await StopNodeAsync(); Set(LmState.Off, "LM stopped."); }
        finally { _switch.Release(); }
    }

    private async Task StopNodeAsync()
    {
        var fleet = _fleet; _fleet = new();
        foreach (var member in fleet) await member.Lm.DisposeAsync();
        var n = _node; _node = null;
        if (n is not null) await n.DisposeAsync();
        _boost?.Dispose(); _boost = null;
        StopExe();
        ReleaseLock();
    }

    private void StopExe()
    {
        var pid = _exePid; _exePid = null;
        var path = LastExePath;
        ExeReadyAt = null;
        if (pid is int id)
        {
            try { ExeHost.Stop(id); } catch (Exception ex) { _log.Warn("lm", "Couldn't stop the LM program: " + ex.Message); }
        }
        if (path is { Length: > 0 })
        {
            foreach (var leftover in ExeHost.Find(path))
            {
                if (leftover == pid) continue;
                try { ExeHost.Stop(leftover); } catch { }
            }
        }
    }

    private void StartExternal(LmSettings s, IReadOnlyList<LmLanCandidate> adapters, IReadOnlyList<LmFolderLan> folders)
    {
        var pick = LmLanPick.Choose(s.LanIp, adapters, folders);
        LastPick = pick;
        if (pick.Disagree.Count > 0) _log.Warn("lm", LmLanPick.DisagreeWarn(pick.Disagree, pick.Address));
        _lan = pick.Address;
        var ip = pick.Address?.ToString();

        string? exe;
        string label;
        string args = "";
        string? workOverride = null;
        if (s.Mode == LmMode.Custom)
        {
            label = "Custom LM";
            if (string.IsNullOrWhiteSpace(s.CustomExePath))
            {
                Set(LmState.Error, "Custom LM needs the path to the executable (Settings → LM).", "warn");
                return;
            }
            try { exe = Path.GetFullPath(s.CustomExePath.Trim()); }
            catch (Exception)
            {
                Set(LmState.Error, "Custom LM path isn't a valid file path. Check the path in Settings.", "warn");
                return;
            }
            args = s.CustomExeArgs?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(s.CustomExeWorkDir))
            {
                try { workOverride = Path.GetFullPath(s.CustomExeWorkDir.Trim()); }
                catch (Exception)
                {
                    Set(LmState.Error, "Custom LM working directory isn't a valid folder path. Check it in Settings.", "warn");
                    return;
                }
                if (!Directory.Exists(workOverride))
                {
                    Set(LmState.Error, "Custom LM working directory wasn't found. Leave it blank to use the exe folder.", "warn");
                    return;
                }
            }
        }
        else if (s.Mode == LmMode.Official)
        {
            label = "Official LM";
            IReadOnlyList<string> dirs;
            try { dirs = OfficialFolders() ?? Array.Empty<string>(); } catch { dirs = Array.Empty<string>(); }
            exe = LmSettings.ResolveOfficialExe(s.OfficialExePath, dirs);
            if (string.IsNullOrWhiteSpace(exe))
            {
                Set(LmState.Error, "Official LM needs vsac29_Release_LM.exe. Set its path in Settings, or add a game folder that has it.", "warn");
                return;
            }
        }
        else
        {
            label = "Lite Monitor";
            exe = string.IsNullOrWhiteSpace(s.LiteExePath) ? LmSettings.SuggestedLitePath() : s.LiteExePath.Trim();
            if (string.IsNullOrWhiteSpace(exe))
            {
                Set(LmState.Error, "Lite Monitor needs the path to LiteMonitor.exe (Settings → Lite Monitor).", "warn");
                return;
            }
            exe = Path.GetFullPath(exe);
            if (!File.Exists(exe))
            {
                Set(LmState.Error, "Lite Monitor wasn't found at that path. Check LiteMonitor.exe in Settings.", "warn");
                return;
            }
            try { LmLiteConfig.ApplyToExeFolder(exe, ip, s.LiteSubLmMode, s.LiteCpuExclusion, s.LiteDeferShutdown); }
            catch (Exception ex)
            {
                Set(LmState.Error, "Couldn't update Lite Monitor's lmnfig.ini: " + ex.Message, "error");
                return;
            }
        }

        if (!File.Exists(exe) && s.Mode is LmMode.Official or LmMode.Custom)
        {
            Set(LmState.Error, label + " wasn't found at " + exe + ". Check the path in Settings.", "warn");
            return;
        }

        LastExePath = exe;
        var already = ExeHost.Find(exe);
        if (already.Count > 0)
        {
            _exePid = already[0];
            ExeReadyAt = DateTimeOffset.UtcNow;
            Set(LmState.Running, $"{label} is already running. Cabs use LM IP {ip ?? "(set in that program's settings)"}.");
            return;
        }
        string? netNote = null;
        if (s.Mode == LmMode.Official)
        {
            var workDir = workOverride ?? (Path.GetDirectoryName(exe) ?? "");
            try { netNote = ConfigConflictFix.TryFix(Path.Combine(workDir, GameFolderService.LmIni), forLm: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Set(LmState.Error, ConfigConflictFix.LmWriteFailed, "error");
                return;
            }
            if (netNote is not null) _log.Info("lm", netNote);
        }
        try
        {
            var work = workOverride ?? (Path.GetDirectoryName(exe) ?? "");
            _exePid = ExeHost.Start(exe, work, args);
            ExeReadyAt = DateTimeOffset.UtcNow;
            var started = $"{label} started. Cabs use LM IP {ip ?? "(set in that program's settings)"}.";
            if (netNote is { Length: > 0 }) started += " " + netNote;
            Set(LmState.Running, started);
        }
        catch (Exception ex)
        {
            _exePid = null;
            Set(LmState.Error, $"{label} didn't start ({ex.Message}).", "warn");
        }
    }

    private void ReleaseLock() { _lock?.Dispose(); _lock = null; }

    /// <summary>Listen on the discovery port for an LM announce or a direct reply to our cab-shaped probe. Returns its IP, or null.</summary>
    public static async Task<IPAddress?> OtherLmAsync(IPAddress lan, ushort port, int ms, CancellationToken ct)
    {
        var sockets = new List<UdpClient>();
        try
        {
            void Add(IPAddress ip)
            {
                var u = new UdpClient(AddressFamily.InterNetwork);
                u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                u.Client.Bind(new IPEndPoint(ip, port));
                u.EnableBroadcast = true;
                sockets.Add(u);
            }
            try { Add(lan); } catch (SocketException) { }
            foreach (var b in BroadcastBinding.ExtraReceiveAddresses(lan, OperatingSystem.IsWindows(), BroadcastBinding.LocalMask(lan)))
                try { Add(b); } catch (SocketException) { }
            if (sockets.Count == 0) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ms);
            var tasks = sockets.Select(async u =>
            {
                while (!cts.IsCancellationRequested)
                {
                    UdpReceiveResult r;
                    try { r = await u.ReceiveAsync(cts.Token); } catch { return null; }
                    if (r.RemoteEndPoint.Address.Equals(lan)) continue;
                    if (DiscoveryPacket.TryParse(r.Buffer, out var a) && a.IsLm) { cts.Cancel(); return r.RemoteEndPoint.Address; }
                }
                return (IPAddress?)null;
            }).ToList();
            // Receive first, then probe, so a fast official-LM reply is not missed.
            SendOtherLmProbe(sockets, lan, port);
            var all = await Task.WhenAll(tasks);
            return all.FirstOrDefault(a => a is not null);
        }
        finally { foreach (var s in sockets) s.Dispose(); }
    }

    /// <summary>Broadcast a cab-shaped announce so a running official or stand-in LM can reply immediately (flag 1), instead of waiting for its periodic announce.</summary>
    internal static void SendOtherLmProbe(IEnumerable<UdpClient> sockets, IPAddress lan, ushort port)
    {
        var pkt = new DiscoveryPacket
        {
            Address = lan,
            Port = port,
            Flag = 0,
            Group = 3,
            Role = DiscoveryPacket.RoleClient,
            TerminalIndex = 0,
            SessionPort = 0,
        }.ToBytes();
        var dest = new IPEndPoint(IPAddress.Broadcast, port);
        foreach (var u in sockets)
        {
            try { u.Send(pkt, dest); } catch { }
            try { u.Send(pkt, new IPEndPoint(lan, port)); } catch { }
        }
    }

    public bool OtherLmSeenWhileRunning => Volatile.Read(ref _otherLmSeen) == 1
        || _fleet.Any(m => m.Lm.OtherLmSeenWhileRunning);

    /// <summary>True when another LM appeared and the built-in LM should switch off. False when Ignore other LMs is on.</summary>
    public bool ShouldStopForOtherLm => OtherLmSeenWhileRunning && !_settings.IgnoreOtherLms
        && _fleet.All(m => !m.Lm._settings.IgnoreOtherLms);

    public async ValueTask DisposeAsync() { StopLanWatch(); await StopNodeAsync(); _switch.Dispose(); }
}
