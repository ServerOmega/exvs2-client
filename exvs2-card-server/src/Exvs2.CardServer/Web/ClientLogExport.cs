using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>Options for a log-export preview or zip. Range is session (this Client process), 24h, or all.</summary>
public sealed class LogExportOptions
{
    public string? Range { get; set; }
    public bool IncludeRender { get; set; }
    public bool RedactIps { get; set; } = true;
    public int? MaxMb { get; set; } = DefaultMaxMb;
    /// <summary>"download" (browser) or "downloads" (the user's Downloads folder).</summary>
    public string? Destination { get; set; }

    public const int DefaultMaxMb = 50;
    public const int MaxMaxMb = 1024;

    public string RangeKey() => (Range ?? "session").Trim().ToLowerInvariant() switch
    {
        "24h" or "day" or "24" => "24h",
        "all" or "*" => "all",
        _ => "session",
    };

    public string DestKey() => string.Equals(Destination, "downloads", StringComparison.OrdinalIgnoreCase) ? "downloads" : "download";

    public int? CapBytes()
    {
        if (MaxMb is null) return DefaultMaxMb * 1024 * 1024;
        if (MaxMb <= 0) return null;
        return Math.Min(MaxMb.Value, MaxMaxMb) * 1024 * 1024;
    }
}

/// <summary>One cab folder considered for the export (name, path, hook / bngrw / lmgrw hashes, runner, hook label/kind, game build, Play tick).</summary>
public sealed record LogExportCab(
    string Name,
    string Id,
    string Path,
    string? HookSha256,
    string? Runner,
    string? HookLabel = null,
    string? HookKind = null,
    string? GameBuild = null,
    bool Play = true,
    IReadOnlyList<string>? Settings = null,
    string? CardDllSha256 = null,
    string? LmDllSha256 = null);

/// <summary>One file in the plan: a disk file or a generated text entry, included or skipped with a reason.</summary>
public sealed record LogExportItem(
    string ZipPath,
    string? SourcePath,
    string Kind,
    long Size,
    bool Included,
    string? SkipReason,
    bool Generated = false);

/// <summary>The files that would go into a zip, plus the system-info text.</summary>
public sealed class LogExportPlan
{
    public required IReadOnlyList<LogExportItem> Files { get; init; }
    public long TotalBytes { get; init; }
    public required string SystemInfo { get; init; }
    public required string FileName { get; init; }
    public DateTimeOffset? Since { get; init; }
    public IReadOnlyList<LogExportCab> Cabs { get; init; } = Array.Empty<LogExportCab>();
}

/// <summary>
/// [2026-11-29] Operator log export: one redacted zip of Client, card-server, stand-in LM and per-cab hook / render /
/// frametiming logs, plus system info and hook ini settings. Never includes the game, hook DLL, shader dumps or backups.
/// </summary>
public static class ClientLogExport
{
    /// <summary>Test seam: the Downloads folder (Linux and Windows). Null uses the real user Downloads directory.</summary>
    public static Func<string>? DownloadsDirectoryOverride { get; set; }

    /// <summary>Test seam: "now" and the start of this Client process (last session).</summary>
    public static Func<DateTimeOffset>? Now { get; set; }
    public static DateTimeOffset? SessionStartOverride { get; set; }

    public static readonly DateTimeOffset ProcessStart = ProcessStartTime();

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly Encoding Utf8 = new UTF8Encoding(false);

    static readonly string[] SecretNames =
    {
        "tag.secret", "lm.code", "card.ini", "cardserver.db",
    };
    static readonly string[] SecretNameEnds = { ".secret", ".key", ".pem" };

    public static DateTimeOffset? Since(LogExportOptions o, DateTimeOffset? now = null)
    {
        var t = now ?? Clock();
        return o.RangeKey() switch
        {
            "all" => null,
            "24h" => t.AddHours(-24),
            _ => SessionStartOverride ?? ProcessStart,
        };
    }

    /// <summary>Public hook version written in an export when the SHA matches this Client's shipped hook (not the long internal string).</summary>
    public static string OfficialHookVersion
    {
        get
        {
            var label = HookDllSettings.ShippedHookLabel;
            var i = label.IndexOf(' ');
            return i < 0 ? label : label[..i];
        }
    }

    public static IReadOnlyList<LogExportCab> CabsOf(ClientRuntime rt)
    {
        var list = new List<LogExportCab>();
        IReadOnlyList<CabLaunchProfile> profiles = Array.Empty<CabLaunchProfile>();
        try { profiles = rt.Parity.Cabs.Profiles(); } catch { /* no Linux profiles yet */ }
        HookTrust? trust = null;
        try { trust = rt.Parity.Cabs.Hooks; } catch { }
        string? shippedSha = null;
        try { if (rt.Hooks.HasShipped) shippedSha = HookTrust.HashOf(rt.Hooks.ShippedDll); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var e in rt.Games.List())
        {
            string? sha = null, runner = null, label = null, kind = null, build = null, card = null, lm = null;
            try { sha = HookTrust.HashOf(System.IO.Path.Combine(e.Path, ExeFingerprints.HookDllName)); } catch (IOException) { }
            try { card = GameDlls.CardSha256(e.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { lm = GameDlls.LmSha256(e.Path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            HookIdentity(sha, trust, shippedSha, out label, out kind);
            try { build = GameBuildOf(e.Path); } catch { }
            try
            {
                if (OperatingSystem.IsWindows()) runner = "Windows (native)";
                else
                {
                    var linux = profiles.FirstOrDefault(p => p.Name == e.Name)?.Linux;
                    runner = LinuxRunner.DisplayName(linux);
                }
            }
            catch { }
            IReadOnlyList<string>? settings = null;
            try { settings = CabSettingsLines(rt.Games.State(e.Id), server => CabGamePorts.IsOurs(rt, server)); } catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
            list.Add(new LogExportCab(e.Name, e.Id, e.Path, sha, runner, label, kind, build, e.LaunchWithPlay, settings, card, lm));
        }
        return list;
    }

    /// <summary>
    /// [2026-12-05] A config.ini Server= value that is safe to share: loopback and localhost stay as they are; this PC's own LAN
    /// address and any other address are replaced by a plain label (the port stays, it names no one). Never a real IP.
    /// </summary>
    public static string MaskServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server)) return "(not set)";
        var host = CabGamePorts.HostFromServer(server) ?? "";
        var port = CabGamePorts.PortFromServer(server);
        var bare = host.Trim('[', ']');
        var loop = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(bare, out var ip) && System.Net.IPAddress.IsLoopback(ip));
        var shown = loop ? host : CabGamePorts.IsThisPc(server) ? "(this PC's own address)" : "(another PC)";
        return port is { } p ? shown + ":" + p : shown;
    }

    /// <summary>
    /// [2026-12-05] The lines the export shows per cab: config.ini Server= (masked, with whether this Client opens that port) and the
    /// test / dev menu settings the Client can read. No card ids, serials, secrets or non-loopback addresses.
    /// </summary>
    public static IReadOnlyList<string> CabSettingsLines(GameFolderState st, Func<string?, bool> clientOpensServer)
    {
        var l = new List<string>();
        var opens = string.IsNullOrWhiteSpace(st.Server) ? "" : clientOpensServer(st.Server) ? " (a port this Client opens)" : " (NOT a port this Client opens)";
        l.Add("config.ini Server=" + MaskServer(st.Server) + opens);
        l.Add("running: " + (string.IsNullOrWhiteSpace(st.Running) ? "no" : "yes") + "; Client card on: " + (st.UseClientCard ? "yes" : "no") + "; Client card file present: " + (st.HasClientCard ? "yes" : "no"));
        string V(string? x) => string.IsNullOrWhiteSpace(x) ? "-" : x.Trim();
        l.Add($"config.ini: Windowed={V(st.Windowed)} BorderlessWindow={V(st.BorderlessWindow)} Resolution={V(st.Resolution)} FramerateLimit={V(st.FramerateLimit)}");
        if (!st.HasTestMode) l.Add("test menu file: " + (string.IsNullOrWhiteSpace(st.TestModeProblem) ? "not found" : st.TestModeProblem));
        else
        {
            string N(int? v) => v?.ToString() ?? "-";
            if (st.DevOptions is { } d)
                l.Add($"dev menu: keyDelay={N(d.KeyDelay)} debug6={N(d.Debug6)} debug27={N(d.Debug27)} wanGroup={N(d.WanMatchingGroupId)} lanGroup={N(d.LanMatchingGroupId)} winstreak={N(d.InitWinstreakCount)} routeStages={N(d.RouteBattleStageNum)}");
            if (st.UseGamePad is { } gp) l.Add("test menu: useGamePad=" + gp);
            if (st.TestMenuValues is { Count: > 0 } tv)
                l.Add("test menu: " + string.Join(" ", tv.Where(x => x.Value is not null).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value)));
        }
        l.AddRange(ControllerLines(st.Path));
        return l;
    }

    /// <summary>
    /// [2026-12-10] What the game's input hook reads for pads, so a "pad works in the tester but not in game" report can be
    /// checked: config.ini [controller] / [controller-1] (Enabled, Mode, DeviceId, Name, button numbers; a device Path is only
    /// said to be set, never printed) and [xinput]. Nothing here is a secret.
    /// </summary>
    public static IReadOnlyList<string> ControllerLines(string? folder)
    {
        var l = new List<string>();
        if (string.IsNullOrWhiteSpace(folder)) return l;
        try
        {
            var file = System.IO.Path.Combine(folder, "config.ini");
            if (!File.Exists(file)) return l;
            var ini = IniText.Parse(File.ReadAllBytes(file));
            foreach (var sec in new[] { "controller", "controller-1" })
            {
                if (!ini.HasSection(sec)) continue;
                string G(string k) { var v = ini.Get(sec, k); return string.IsNullOrWhiteSpace(v) ? "-" : v.Trim(); }
                var path = string.IsNullOrWhiteSpace(ini.Get(sec, "Path")) ? "no" : "set";
                l.Add($"config.ini [{sec}]: Enabled={G("Enabled")} Mode={G("Mode")} DeviceId={G("DeviceId")} Name={G("Name")} Path={path} " +
                      $"A={G("A")} B={G("B")} C={G("C")} D={G("D")} Start={G("Start")} Coin={G("Coin")} Card={G("Card")}");
            }
            if (ini.HasSection("xinput")) l.Add("config.ini [xinput]: EmulatedXInputEnabled=" + (string.IsNullOrWhiteSpace(ini.Get("xinput", "EmulatedXInputEnabled")) ? "-" : ini.Get("xinput", "EmulatedXInputEnabled")!.Trim()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return l;
    }

    /// <summary>
    /// [2026-12-10] The pads Windows lists right now (the same list the Controls page uses): name, how the game can read it
    /// (XInput slot and/or DirectInput number) and its USB vendor:product id. Shown in system-info.txt next to the Hardware block.
    /// </summary>
    public static IReadOnlyList<string> PadListLines(Exvs2.CardServer.Local.Input.IPadSystem? sys = null)
    {
        var l = new List<string>();
        try
        {
            sys ??= new Exvs2.CardServer.Local.Input.WindowsPadSystem();
            if (!sys.Available) return l;
            foreach (var p in Exvs2.CardServer.Local.Input.PadLogic.Enumerate(sys))
                l.Add($"  {p.Label}: {(p.XSlot is { } x ? "XInput slot " + x : "no XInput slot")}; {(p.DiId is { } d ? "DirectInput number " + d : "no DirectInput number")}; id {p.VidPid ?? "unknown"}; {p.Buttons} buttons, {p.Axes} axes{(p.HasPov ? ", D-pad hat" : "")}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or IOException) { }
        return l;
    }

    /// <summary>Classify a hook SHA for the export. The official shipped build shows its public version (1.3.6), and the older official 1.3.5-nnm1, 1.3.5, 1.3.4 (with or without spike hold), 1.3.3, 1.3.2 and 1.3.1 show their own. Other official hashes say official with no invented version. Anything else present is "custom/dev build".</summary>
    public static void HookIdentity(string? sha, HookTrust? trust, string? shippedSha, out string? label, out string? kind)
    {
        label = null;
        kind = null;
        if (string.IsNullOrWhiteSpace(sha)) return;
        // [0.1.0-pre.8] the hook folder can still hold an older official hook (for example 1.3.7) until it is refreshed; that one keeps its own version
        var officialShipped = sha.Equals(ExeFingerprints.CurrentHookDllSha256, StringComparison.OrdinalIgnoreCase)
            || (shippedSha is { Length: > 0 } s && sha.Equals(s, StringComparison.OrdinalIgnoreCase)
                && !ExeFingerprints.KnownHookDllSha256.Any(k => !k.Equals(ExeFingerprints.CurrentHookDllSha256, StringComparison.OrdinalIgnoreCase) && k.Equals(sha, StringComparison.OrdinalIgnoreCase)));
        if (officialShipped)
        {
            label = OfficialHookVersion;
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1320Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.20";   // [0.1.0-pre.23] the pre.22 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1319Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.19";   // [0.1.0-pre.22] the pre.21 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1318Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.18";   // [0.1.0-pre.21] the pre.20 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1317Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.17";   // [0.1.0-pre.20] the pre.19 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1316Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.16";   // [0.1.0-pre.19] the pre.18 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1315Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.15";   // [0.1.0-pre.18] the pre.16 / pre.17 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1314Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.14";   // [0.1.0-pre.16] the pre.15 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1313Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.13";   // [0.1.0-pre.15] the pre.13 / pre.14 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1312Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.12";   // [0.1.0-pre.13] the hook of the last test builds keeps its own version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1311Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.11";   // [2026-12-13] the pre.12 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook1310Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.10";   // [0.1.0-pre.12] the pre.11 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook139Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.9";   // [0.1.0-pre.11] the pre.10 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook138Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.8";   // [0.1.0-pre.10] the pre.9 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook137Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.7";   // [0.1.0-pre.9] the pre.8 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook136Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.6";   // [0.1.0-pre.8] the pre.7 hook keeps its own public version
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.HookNnm1Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.5-nnm1";
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook135Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.5";
            kind = "official";
            return;
        }
        if ((sha.Equals(ExeFingerprints.Hook134Sha256, StringComparison.OrdinalIgnoreCase) || sha.Equals(ExeFingerprints.Hook134Hold1Sha256, StringComparison.OrdinalIgnoreCase)) && trust?.Official(sha) != false)
        {
            label = "1.3.4";
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook133Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.3";
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook132Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.2";
            kind = "official";
            return;
        }
        if (sha.Equals(ExeFingerprints.Hook131Sha256, StringComparison.OrdinalIgnoreCase) && trust?.Official(sha) != false)
        {
            label = "1.3.1";
            kind = "official";
            return;
        }
        if (trust?.Official(sha) == true)
        {
            kind = "official";
            return;
        }
        kind = "custom/dev build";
    }

    public static string? GameBuildOf(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
            foreach (var exe in Directory.EnumerateFiles(path, "vsac*_Release.exe"))
                if (GameVersion.FromExeName(exe) is { } v) return v;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    public static string HookLine(LogExportCab c)
    {
        if (string.IsNullOrWhiteSpace(c.HookSha256)) return SafeName(c.Name) + ": (no hook DLL)";
        var s = SafeName(c.Name) + ": SHA-256 " + c.HookSha256;
        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(c.HookLabel)) bits.Add(c.HookLabel);
        if (!string.IsNullOrWhiteSpace(c.HookKind) && !string.Equals(c.HookKind, c.HookLabel, StringComparison.OrdinalIgnoreCase))
            bits.Add(c.HookKind);
        if (bits.Count > 0) s += "  (" + string.Join(", ", bits) + ")";
        return s;
    }

    /// <summary>One cab's hash for bngrw.dll or lmgrw.dll (hash only; "no …" when the file is missing).</summary>
    public static string GameDllLine(LogExportCab c, string fileName, string? sha)
    {
        var name = SafeName(c.Name);
        return string.IsNullOrWhiteSpace(sha) ? name + ": (no " + fileName + ")" : name + ": SHA-256 " + sha;
    }

    public static string ManifestText(LogExportPlan plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Hook DLLs:");
        if (plan.Cabs.Count == 0) sb.AppendLine("  (none)");
        else foreach (var c in plan.Cabs) sb.AppendLine("  " + HookLine(c));
        sb.AppendLine();
        sb.AppendLine("Card reader DLLs (bngrw):");
        if (plan.Cabs.Count == 0) sb.AppendLine("  (none)");
        else foreach (var c in plan.Cabs) sb.AppendLine("  " + GameDllLine(c, GameDlls.CardDllName, c.CardDllSha256));
        sb.AppendLine();
        sb.AppendLine("LM DLLs (lmgrw):");
        if (plan.Cabs.Count == 0) sb.AppendLine("  (none)");
        else foreach (var c in plan.Cabs) sb.AppendLine("  " + GameDllLine(c, GameDlls.LmDllName, c.LmDllSha256));
        sb.AppendLine();
        sb.AppendLine("path	size	kind	status");
        foreach (var f in plan.Files)
            sb.AppendLine(f.ZipPath + "	" + f.Size + "	" + f.Kind + "	" + (f.Included ? "included" : "skipped" + (f.SkipReason is { } r ? " (" + r + ")" : "")));
        return sb.ToString();
    }

    public static string SystemInfoText(ClientRuntime rt, IReadOnlyList<LogExportCab> cabs, LogExportOptions o, DateTimeOffset now, DateTimeOffset? since)
        => SystemInfoText(cabs, o, now, since, BuildInfo.Display);

    public static string SystemInfoText(IReadOnlyList<LogExportCab> cabs, LogExportOptions o, DateTimeOffset now, DateTimeOffset? since, string? clientVersion = null)
    {
        try
        {
            var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
            var plat = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "other";
            var play = cabs.Count(c => c.Play);
            var sb = new StringBuilder();
            sb.AppendLine("EXVS2 Client log export");
            sb.AppendLine("Exported at: " + now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            sb.AppendLine("Client version: " + (clientVersion ?? BuildInfo.Display));
            sb.AppendLine("OS: " + os);
            sb.AppendLine("Platform: " + plat);
            sb.AppendLine("Game folders: " + cabs.Count);
            sb.AppendLine("Cabs ticked for Play: " + play);
            sb.AppendLine();
            sb.AppendLine("Game build:");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs) sb.AppendLine("  " + SafeName(c.Name) + ": " + (string.IsNullOrWhiteSpace(c.GameBuild) ? "unknown" : c.GameBuild));
            sb.AppendLine();
            sb.AppendLine("Runner / Proton:");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs) sb.AppendLine("  " + SafeName(c.Name) + ": " + (c.Runner ?? (OperatingSystem.IsWindows() ? "Windows (native)" : "not set")));
            sb.AppendLine();
            sb.AppendLine("Cab settings:");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs)
            {
                sb.AppendLine("  " + SafeName(c.Name) + ":");
                if (c.Settings is { Count: > 0 } ss) foreach (var line in ss) sb.AppendLine("    " + line);
                else sb.AppendLine("    (unreadable)");
            }
            sb.AppendLine();
            sb.AppendLine("Hook:");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs) sb.AppendLine("  " + HookLine(c));
            sb.AppendLine();
            sb.AppendLine("Card reader (bngrw):");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs) sb.AppendLine("  " + GameDllLine(c, GameDlls.CardDllName, c.CardDllSha256));
            sb.AppendLine();
            sb.AppendLine("LM library (lmgrw):");
            if (cabs.Count == 0) sb.AppendLine("  (none)");
            else foreach (var c in cabs) sb.AppendLine("  " + GameDllLine(c, GameDlls.LmDllName, c.LmDllSha256));
            sb.AppendLine();
            LogExportHardware.HardwareSnapshot hw;
            try { hw = LogExportHardware.Collect(cabs.Select(c => c.Path)); }
            catch { hw = LogExportHardware.Blank(); }
            LogExportHardware.Append(sb, hw);
            sb.AppendLine();
            // [2026-12-14] Firewall profile state, Public / Private network, adapters (IPs masked) and any VPN adapter: what a "the cab can't reach the LM" report needs.
            LogExportNetwork.NetworkSnapshot net;
            try { net = LogExportNetwork.Collect(); }
            catch { net = LogExportNetwork.Blank(); }
            LogExportNetwork.Append(sb, net);
            sb.AppendLine();
            sb.AppendLine("Game controllers (as Windows lists them now):");
            var pads = PadListLines();
            if (pads.Count == 0) sb.AppendLine("  (none)");
            else foreach (var pl in pads) sb.AppendLine(pl);
            sb.AppendLine();
            sb.AppendLine("Export options:");
            sb.AppendLine("  Range: " + o.RangeKey() + (since is { } s ? " (since " + s.ToString("yyyy-MM-dd HH:mm:ss zzz") + ")" : ""));
            sb.AppendLine("  Include render logs: " + (o.IncludeRender ? "yes" : "no"));
            sb.AppendLine("  Redact IPs: " + (o.RedactIps ? "yes" : "no"));
            sb.AppendLine("  Size cap: " + (o.CapBytes() is { } cap ? (cap / (1024 * 1024)) + " MB" : "none"));
            var text = sb.ToString();
            text = LogExportRedactor.UserPath(text);
            return LogExportRedactor.Text(text, o.RedactIps);
        }
        catch
        {
            try
            {
                return "EXVS2 Client log export\nExported at: " + now.ToString("yyyy-MM-dd HH:mm:ss zzz")
                    + "\nClient version: " + (clientVersion ?? BuildInfo.Display) + "\n(system info unavailable)\n";
            }
            catch
            {
                return "EXVS2 Client log export\n(system info unavailable)\n";
            }
        }
    }

    public static LogExportPlan BuildPlan(
        string dataDir,
        string? configPath,
        IReadOnlyList<LogExportCab> cabs,
        IReadOnlyList<LogLine>? feed,
        LogExportOptions o,
        string systemInfo,
        DateTimeOffset now)
    {
        var since = Since(o, now);
        var items = new List<LogExportItem>();

        void AddGenerated(string zip, string kind, string text) =>
            items.Add(new LogExportItem(zip, null, kind, Utf8.GetByteCount(text), true, null, true));

        AddGenerated("system-info.txt", "system", systemInfo);

        var feedText = FormatFeed(feed, since);
        AddGenerated("client/log-feed.txt", "client", feedText);

        var logsDir = System.IO.Path.Combine(dataDir, "logs");
        CollectDir(items, logsDir, "logs", since, (name, _) =>
        {
            if (IsSecretFile(name) || IsExcludedName(name)) return "excluded";
            if (name.StartsWith("cardserver-", StringComparison.OrdinalIgnoreCase)) return "card-server";
            if (name.StartsWith("lm-", StringComparison.OrdinalIgnoreCase)) return "lm";
            if (name.StartsWith("client-", StringComparison.OrdinalIgnoreCase)) return "client";
            // Other files in data/logs are stand-in / card-server related; still skip binaries and backups.
            if (IsLogName(name)) return "logs";
            return null;
        });

        // [2026-12-14] No lm-traffic log means the built-in LM never got a request from a cab. Say so in system-info.txt, so the file isn't just missing.
        {
            var lmNote = LmTrafficNote(items);
            if (lmNote is not null)
            {
                systemInfo = systemInfo.TrimEnd() + "\n\n" + lmNote + "\n";
                var at = items.FindIndex(f => f.ZipPath == "system-info.txt");
                if (at >= 0) items[at] = new LogExportItem("system-info.txt", null, "system", Utf8.GetByteCount(systemInfo), true, null, true);
            }
        }

        if (configPath is { Length: > 0 } && File.Exists(configPath))
            MaybeAdd(items, configPath, "config/" + System.IO.Path.GetFileName(configPath), "config", since, force: true);
        var clientJson = System.IO.Path.Combine(dataDir, "client.json");
        if (File.Exists(clientJson))
            MaybeAdd(items, clientJson, "config/client.json", "config", since, force: true);
        foreach (var extra in new[] { "server.json", "cardserver.json" })
        {
            var p = System.IO.Path.Combine(dataDir, extra);
            if (File.Exists(p) && !PathsEqual(p, configPath))
                MaybeAdd(items, p, "config/" + extra, "config", since, force: true);
            var nextTo = configPath is { Length: > 0 } ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(configPath) ?? "", extra) : null;
            if (nextTo is not null && File.Exists(nextTo) && !PathsEqual(nextTo, configPath) && !PathsEqual(nextTo, p))
                MaybeAdd(items, nextTo, "config/" + extra, "config", since, force: true);
        }

        foreach (var cab in cabs)
        {
            if (string.IsNullOrWhiteSpace(cab.Path) || !Directory.Exists(cab.Path)) continue;
            var prefix = "cabs/" + SafeName(cab.Name) + "/";
            CollectCab(items, cab.Path, prefix, since, o.IncludeRender);
        }

        ApplySizeCap(items, o.CapBytes());

        var included = items.Where(f => f.Included).ToList();
        var total = included.Sum(f => f.Size);
        var stamp = now.ToString("yyyyMMdd-HHmmss");
        return new LogExportPlan
        {
            Files = items,
            TotalBytes = total,
            SystemInfo = systemInfo,
            FileName = "exvs2-logs-" + stamp + ".zip",
            Since = since,
            Cabs = cabs,
        };
    }

    public static LogExportPlan Plan(ClientRuntime rt, LogExportOptions o, DateTimeOffset? now = null)
    {
        var t = now ?? Clock();
        var cabs = CabsOf(rt);
        var sys = SystemInfoText(rt, cabs, o, t, Since(o, t));
        IReadOnlyList<LogLine> feed;
        try { feed = rt.Log.Since(0, LogFeed.Capacity); } catch { feed = Array.Empty<LogLine>(); }
        return BuildPlan(rt.Config.DataDir, rt.Config.Path, cabs, feed, o, sys, t);
    }

    /// <summary>Build the zip and include the generated client log feed text.</summary>
    public static byte[] Zip(ClientRuntime rt, LogExportOptions o, out LogExportPlan plan, DateTimeOffset? now = null)
    {
        plan = Plan(rt, o, now);
        IReadOnlyList<LogLine> feed;
        try { feed = rt.Log.Since(0, LogFeed.Capacity); } catch { feed = Array.Empty<LogLine>(); }
        var feedText = LogExportRedactor.Text(FormatFeed(feed, plan.Since), o.RedactIps);
        return ZipWithFeed(plan, o, feedText);
    }

    public static byte[] ZipWithFeed(LogExportPlan plan, LogExportOptions o, string feedText)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.txt", Utf8.GetBytes(ManifestText(plan)));
            foreach (var f in plan.Files.Where(x => x.Included))
            {
                if (f.ZipPath == "system-info.txt")
                {
                    WriteEntry(zip, f.ZipPath, Utf8.GetBytes(plan.SystemInfo));
                    continue;
                }
                if (f.ZipPath == "client/log-feed.txt")
                {
                    WriteEntry(zip, f.ZipPath, Utf8.GetBytes(feedText));
                    continue;
                }
                if (f.SourcePath is { } src && File.Exists(src))
                {
                    var raw = ReadShared(src);
                    var body = LogExportRedactor.LooksLikeJsonConfig(src)
                        ? LogExportRedactor.JsonConfig(raw, o.RedactIps)
                        : FilterAndRedact(src, raw, plan.Since, o.RedactIps);
                    WriteEntry(zip, f.ZipPath, Utf8.GetBytes(body));
                }
            }
        }
        return ms.ToArray();
    }

    public static string DownloadsDirectory()
    {
        if (DownloadsDirectoryOverride is { } f) return f();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        if (OperatingSystem.IsWindows())
            return System.IO.Path.Combine(string.IsNullOrWhiteSpace(home) ? "C:\\" : home, "Downloads");
        var xdg = Environment.GetEnvironmentVariable("XDG_DOWNLOAD_DIR");
        if (!string.IsNullOrWhiteSpace(xdg))
            return Environment.ExpandEnvironmentVariables(xdg.Replace("$HOME", home).Replace("${HOME}", home).Trim().Trim('"'));
        try
        {
            var cfg = System.IO.Path.Combine(home, ".config", "user-dirs.dirs");
            if (File.Exists(cfg))
            {
                foreach (var line in File.ReadAllLines(cfg))
                {
                    var s = line.Trim();
                    if (!s.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
                    var v = s["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"');
                    v = v.Replace("$HOME", home).Replace("${HOME}", home);
                    if (v.Length > 0) return v;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return System.IO.Path.Combine(string.IsNullOrWhiteSpace(home) ? "/" : home, "Downloads");
    }

    public static object PreviewDto(LogExportPlan plan) => new
    {
        fileName = plan.FileName,
        totalBytes = plan.TotalBytes,
        since = plan.Since,
        files = plan.Files.Select(f => new
        {
            path = f.ZipPath,
            size = f.Size,
            kind = f.Kind,
            included = f.Included,
            skipReason = f.SkipReason,
        }),
    };

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        IResult Ok(object o) => Results.Json(o, Json);

        app.MapGet("/log-export.js", () => ClientWeb.Static(ClientWeb.Asset("log-export.js"), "text/javascript; charset=utf-8"));

        app.MapGet("/api/op/logs/export/preview", (HttpContext h, string? range, bool? includeRender, bool? redactIps, int? maxMb) =>
        {
            Op(h);
            var o = Options(range, includeRender, redactIps, maxMb, null);
            return Ok(PreviewDto(Plan(rt, o)));
        });

        app.MapPost("/api/op/logs/export", async (HttpContext h) =>
        {
            Op(h); Write(h);
            LogExportOptions o;
            try { o = await JsonSerializer.DeserializeAsync<LogExportOptions>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            if (o.MaxMb is < 0 or > LogExportOptions.MaxMaxMb)
                throw new ApiException(400, "max_mb", "The size cap must be between 0 (no cap) and " + LogExportOptions.MaxMaxMb + " MB.");
            var zip = Zip(rt, o, out var plan);
            if (o.DestKey() == "downloads")
            {
                var dir = DownloadsDirectory();
                Directory.CreateDirectory(dir);
                var path = UniquePath(System.IO.Path.Combine(dir, plan.FileName));
                await File.WriteAllBytesAsync(path, zip, h.RequestAborted);
                rt.Log.Info("logs", "Exported a log zip (" + zip.Length + " bytes, " + plan.Files.Count(f => f.Included) + " files).");
                return Ok(new { ok = true, path, fileName = System.IO.Path.GetFileName(path), bytes = zip.Length, files = plan.Files.Count(f => f.Included) });
            }
            rt.Log.Info("logs", "Exported a log zip (" + zip.Length + " bytes, " + plan.Files.Count(f => f.Included) + " files).");
            return Results.File(zip, "application/zip", plan.FileName);
        });
    }

    static LogExportOptions Options(string? range, bool? includeRender, bool? redactIps, int? maxMb, string? dest) => new()
    {
        Range = range,
        IncludeRender = includeRender ?? false,
        RedactIps = redactIps ?? true,
        MaxMb = maxMb ?? LogExportOptions.DefaultMaxMb,
        Destination = dest,
    };

    static void CollectCab(List<LogExportItem> items, string folder, string prefix, DateTimeOffset? since, bool includeRender)
    {
        IEnumerable<string> Top()
        {
            try { return Directory.GetFiles(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        foreach (var path in Top())
        {
            var name = System.IO.Path.GetFileName(path);
            if (IsExcludedName(name) || IsSecretFile(name)) continue;
            var kind = KindOfCabFile(name, includeRender);
            if (kind is null) continue;
            if (kind == "render" && !includeRender)
            {
                items.Add(new LogExportItem(prefix + name, path, "render", SizeOf(path), false, "render logs off"));
                continue;
            }
            // [2026-12-06] The latest hook log, live file and hook ini of a ticked cab always go in, whatever the range: a freeze or crash
            // happens in the run before the Client was restarted, and that run's files are older than this session's start.
            MaybeAdd(items, path, prefix + name, kind, since, force: IsLatestHookFile(name));
        }

        foreach (var sub in new[] { "logs", "frametiming", "exvs2-diag" })
        {
            var dir = System.IO.Path.Combine(folder, sub);
            if (!Directory.Exists(dir)) continue;
            CollectDir(items, dir, prefix + sub, since, (name, _) =>
            {
                if (IsExcludedName(name) || IsSecretFile(name)) return "excluded";
                return KindOfCabFile(name, includeRender) ?? (IsLogName(name) ? "frametiming" : null);
            }, includeRender);
        }
    }

    /// <summary>The three files that say what the hook did in a cab's latest run (the hook's own log, its live file and its ini).</summary>
    public static bool IsLatestHookFile(string name)
        => name.Equals("xinput-hook.log", StringComparison.OrdinalIgnoreCase)
           || name.Equals("xinput-hook-live.json", StringComparison.OrdinalIgnoreCase)
           || name.Equals(HookDllSettings.IniName, StringComparison.OrdinalIgnoreCase);

    static string? KindOfCabFile(string name, bool includeRender)
    {
        if (name.Equals(HookDllSettings.IniName, StringComparison.OrdinalIgnoreCase)
            || name.Equals("exvs2-frametiming.ini", StringComparison.OrdinalIgnoreCase))
            return "ini";
        if (name.Equals("xinput-hook.log", StringComparison.OrdinalIgnoreCase)
            || name.Equals("xinput-hook-trace.log", StringComparison.OrdinalIgnoreCase)
            || name.Equals("xinput-hook-live.json", StringComparison.OrdinalIgnoreCase))
            return "hook";
        if (name.StartsWith("exvs2-render", StringComparison.OrdinalIgnoreCase) && HasLogExt(name))
            return "render";
        if ((name.Contains("frametiming", StringComparison.OrdinalIgnoreCase)
             || name.Contains("frame-timing", StringComparison.OrdinalIgnoreCase)
             || name.StartsWith("exvs2-ft", StringComparison.OrdinalIgnoreCase))
            && (HasLogExt(name) || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
            return "frametiming";
        _ = includeRender;
        return null;
    }

    static void CollectDir(List<LogExportItem> items, string dir, string zipDir, DateTimeOffset? since, Func<string, string, string?> kindOf, bool includeRender = false)
    {
        if (!Directory.Exists(dir)) return;
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        foreach (var path in files)
        {
            var name = System.IO.Path.GetFileName(path);
            var kind = kindOf(name, path);
            if (kind is null) continue;
            if (kind == "excluded") continue;
            if (kind == "render" && !includeRender)
            {
                items.Add(new LogExportItem((zipDir + "/" + name).Replace('\\', '/'), path, "render", SizeOf(path), false, "render logs off"));
                continue;
            }
            MaybeAdd(items, path, (zipDir + "/" + name).Replace('\\', '/'), kind, since);
        }
    }

    public const string LmTrafficNoneNote =
        "LM traffic log: none in this export. The built-in LM wrote no cab traffic, which usually means no cab ever reached it (or the LM traffic log is off, or another LM was in use).";
    public const string LmTrafficOutsideNote =
        "LM traffic log: files exist but none fall in the chosen time range.";

    /// <summary>The note for system-info.txt when no lm-traffic log is part of the export, else null.</summary>
    internal static string? LmTrafficNote(IReadOnlyList<LogExportItem> items)
    {
        static bool Traffic(LogExportItem f) => f.ZipPath.StartsWith("logs/lm-traffic-", StringComparison.OrdinalIgnoreCase);
        if (items.Any(f => Traffic(f) && f.Included)) return null;
        if (items.Any(Traffic)) return LmTrafficOutsideNote;
        return LmTrafficNoneNote;
    }

    static void MaybeAdd(List<LogExportItem> items, string path, string zip, string kind, DateTimeOffset? since, bool force = false)
    {
        zip = zip.Replace('\\', '/');
        var size = SizeOf(path);
        if (!force && since is { } s)
        {
            DateTime mtime;
            try { mtime = File.GetLastWriteTime(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { mtime = DateTime.MinValue; }
            // Daily jsonl files overlap the window if their day or mtime does; we still include and line-filter later.
            if (!DailyLogOverlaps(path, s) && mtime < s.LocalDateTime && File.GetLastWriteTimeUtc(path) < s.UtcDateTime)
            {
                items.Add(new LogExportItem(zip, path, kind, size, false, "outside time range"));
                return;
            }
        }
        items.Add(new LogExportItem(zip, path, kind, size, true, null));
    }

    static bool DailyLogOverlaps(string path, DateTimeOffset since)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var i = name.LastIndexOf('-');
        if (i < 0 || name.Length - i - 1 != 8) return false;
        return DateTime.TryParseExact(name[(i + 1)..], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var day)
            && day.Date >= since.Date.AddDays(-1);
    }

    static void ApplySizeCap(List<LogExportItem> items, int? cap) => CapItems(items, cap);

    internal static void CapItems(List<LogExportItem> items, int? cap)
    {
        if (cap is null) return;
        int Rank(LogExportItem f) => f.Kind switch
        {
            "system" => 0, "ini" => 1, "client" => 2, "config" => 3, "card-server" => 4,
            "lm" => 5, "hook" => 6, "logs" => 5, "frametiming" => 7, "render" => 8, _ => 9,
        };
        var order = items
            .Select((f, i) => (f, i))
            .OrderBy(x => x.f.Included ? 0 : 1)
            .ThenBy(x => Rank(x.f))
            .ThenBy(x => x.i)
            .ToList();
        long used = 0;
        var skip = new HashSet<int>();
        foreach (var (f, i) in order)
        {
            if (!f.Included) continue;
            if (f.Kind == "system" || used + f.Size <= cap.Value) { used += f.Size; continue; }
            skip.Add(i);
        }
        for (var i = 0; i < items.Count; i++)
            if (skip.Contains(i))
                items[i] = items[i] with { Included = false, SkipReason = "over size cap" };
    }


    static string FilterAndRedact(string path, string raw, DateTimeOffset? since, bool redactIps)
    {
        var name = System.IO.Path.GetFileName(path);
        if (since is { } s && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            raw = FilterJsonl(raw, s);
        return LogExportRedactor.Text(raw, redactIps);
    }

    static string FilterJsonl(string raw, DateTimeOffset since)
    {
        var sb = new StringBuilder();
        using var sr = new StringReader(raw);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            if (TryJsonlTime(line, out var t) && t < since) continue;
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    static bool TryJsonlTime(string line, out DateTimeOffset t)
    {
        t = default;
        try
        {
            using var d = JsonDocument.Parse(line);
            if (d.RootElement.TryGetProperty("t", out var p) || d.RootElement.TryGetProperty("at", out p))
            {
                if (p.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.GetString(), out t)) return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    static string FormatFeed(IReadOnlyList<LogLine>? feed, DateTimeOffset? since)
    {
        if (feed is null || feed.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var l in feed)
        {
            if (since is { } s && l.At < s) continue;
            sb.Append(l.At.ToString("O"));
            sb.Append('\t');
            sb.Append(l.Level);
            sb.Append('\t');
            sb.Append(l.Source);
            sb.Append('\t');
            sb.AppendLine(l.Text);
        }
        return sb.ToString();
    }

    static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Utf8, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    static void WriteEntry(ZipArchive zip, string name, byte[] body)
    {
        var e = zip.CreateEntry(name.Replace('\\', '/'), CompressionLevel.SmallestSize);
        using var s = e.Open();
        s.Write(body);
    }

    static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    static string SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "cab";
        var chars = name.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0')
                chars[i] = '_';
        var s = new string(chars).Trim('.', ' ');
        return s.Length == 0 ? "cab" : s.Length > 80 ? s[..80] : s;
    }

    static bool IsSecretFile(string name)
    {
        if (SecretNames.Any(n => name.Equals(n, StringComparison.OrdinalIgnoreCase))) return true;
        return SecretNameEnds.Any(n => name.EndsWith(n, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsExcludedName(string name)
    {
        if (name.Equals(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("rs3a-shader", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("rs3a-shader", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("backup", StringComparison.OrdinalIgnoreCase) || name.Contains("exvs2-backups", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    static bool IsLogName(string name) =>
        HasLogExt(name) || name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    static bool HasLogExt(string name) => name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);

    static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try { return string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = System.IO.Path.GetDirectoryName(path) ?? "";
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var next = System.IO.Path.Combine(dir, stem + "-" + i + ext);
            if (!File.Exists(next)) return next;
        }
        return System.IO.Path.Combine(dir, stem + "-" + Guid.NewGuid().ToString("n")[..8] + ext);
    }

    static DateTimeOffset Clock() => Now?.Invoke() ?? DateTimeOffset.Now;

    static DateTimeOffset ProcessStartTime()
    {
        try { return new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime); }
        catch { return DateTimeOffset.Now; }
    }
}
