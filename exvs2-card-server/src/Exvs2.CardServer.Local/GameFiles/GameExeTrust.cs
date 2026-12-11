using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-06 game exe allowlist] The same idea as <see cref="CardReaderTrust"/> (the folder's <c>bngrw.dll</c>) and
/// <see cref="HookTrust"/> (its hook DLL), for the game exe itself: <c>vsac29_Release.exe</c> in a game folder, and the official LM
/// exe <c>vsac29_Release_LM.exe</c> when the Client starts it. A SHA-256 on <see cref="ExeFingerprints.KnownCabExeSha256"/> (or
/// <see cref="ExeFingerprints.KnownLmExeSha256"/>) is the unmodified game and may go online. A SHA-256 listed in
/// <c>data/dev-exe-override.json</c> is a local test override: it may go online, and the Client does not call it official.
/// Off when the file is missing or empty. [2026-12-10] Only dev builds read that file (Debug, or -p:DevFileOverrides=true,
/// <see cref="DevOverrides"/>); a Release build ignores it, so a modified exe always keeps the cab offline there. Offline and local play always start;
/// a modified, unreadable or missing exe blocks online
/// play only. It judges the file on disk: the hook patches the running game in memory and never changes the file, so a cab
/// running our hook still matches. An exe that is already running is judged by its file the same way (the Client never touches
/// a running game).
/// This type only reads: it never writes, replaces, renames, backs up or deletes any exe, and it never ships or restores one.
/// </summary>
public sealed class GameExeTrust(string dataDir, IReadOnlyCollection<string>? cabOfficial = null, IReadOnlyCollection<string>? lmOfficial = null)
{
    public const string CabFileName = "vsac29_Release.exe";
    public const string LmFileName = "vsac29_Release_LM.exe";
    public const string OverrideFileName = "dev-exe-override.json";

    /// <summary>Banner and "use this server" refusal for one folder whose game exe isn't the original.</summary>
    public const string OnlineModified =
        "Online play is off: this game exe has been modified. Offline play still works. Restore the original game exe to play online.";

    /// <summary>Same, when the exe couldn't be read (for example while another program holds it).</summary>
    public const string OnlineUnreadable =
        "Online play is off: this game exe couldn't be checked. Close any program using it, then try again.";

    /// <summary>Same, for a folder with no game exe at all (the policy skips such folders; this is for a direct check).</summary>
    public const string OnlineMissing = "Online play is off: this folder has no game exe. Put the original game exe in it to play online.";

    /// <summary>Same, when more than one game folder has a problem.</summary>
    public const string OnlineFolders =
        "Online play is off: some game folders have a game exe that has been modified. Offline play still works. Restore the original game exe in each to play online.";

    /// <summary>Receipt for a cab that was going online and was not started.</summary>
    public const string LaunchModified =
        "Not started: this game exe has been modified, so online play is off. Restore the original game exe to play online.";

    public const string LaunchMissing = "Not started: this folder has no game exe. Put the original game exe in it to play online.";

    public const string LaunchUnreadable =
        "Not started: this game exe couldn't be checked, so online play is off. Close any program using it, then try again.";

    /// <summary>Warning on an offline start with a modified exe (the start still goes ahead).</summary>
    public const string WarnOfflineModified =
        "Started with a modified game exe. Offline play works; online play stays off until the original is restored.";

    /// <summary>Warning on a start with a local test override (the start still goes ahead, online included).</summary>
    public const string WarnTestOverride = "Started with a test game exe. This is for local testing only.";

    /// <summary>The official LM exe (only judged when the Client starts it).</summary>
    public const string OnlineLmModified =
        "Online play is off: the LM exe has been modified. Offline play still works. Restore the original LM exe to play online.";

    public const string OnlineLmUnreadable =
        "Online play is off: the LM exe couldn't be checked. Close any program using it, then try again.";

    public const string LaunchLmModified =
        "Not started: the LM exe has been modified, so online play is off. Restore the original LM exe to play online.";

    public enum Kind { Ok, Warn, Block }

    /// <summary><paramref name="Sha256"/> is null when the file is missing, "" when it couldn't be read.</summary>
    public sealed record Advice(Kind Kind, string? Message, string? Sha256, bool Missing = false);

    private readonly object _gate = new();
#if EXVS2_DEV_FILE_OVERRIDES
    private string OverridePath => Path.Combine(dataDir, OverrideFileName);
#else
    // [2026-12-10] Release builds never read the override file, but the data folder is still kept so the constructor parameter is used
    private string DataDir => dataDir;
#endif

    /// <summary>Lowercase hex SHA-256 of a game exe; null when it isn't there or can't be read. Remembered by size and write time.</summary>
    public static string? HashOf(string exePath)
    {
        try { return File.Exists(exePath) ? CachedFileHash.Sha256(exePath)?.ToLowerInvariant() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static string CabPath(string folder) => Path.Combine(folder, CabFileName);

    /// <summary>The unmodified cab exe (shared by every Client). Test overrides don't count. The constructor lists replace the
    /// built-in ones (tests only).</summary>
    public bool OfficialCab(string sha) =>
        !string.IsNullOrWhiteSpace(sha) && (cabOfficial ?? ExeFingerprints.KnownCabExeSha256).Contains(sha, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every official cab-exe SHA-256 on the allow list (test overrides are not included), as uppercase hex.</summary>
    public IReadOnlyList<string> OfficialCabHashes() => IntegrityHashCompare.HexList(cabOfficial ?? ExeFingerprints.KnownCabExeSha256);

    public bool OfficialLm(string sha) =>
        !string.IsNullOrWhiteSpace(sha) && (lmOfficial ?? ExeFingerprints.KnownLmExeSha256).Contains(sha, StringComparer.OrdinalIgnoreCase);

    /// <summary>SHA-256 values in <c>data/dev-exe-override.json</c> (a JSON array, or an object with a "sha256" array). Off by default.
    /// [2026-12-10] Always empty in a Release build: only dev builds read the file (<see cref="DevOverrides"/>).</summary>
    public IReadOnlyList<string> DevOverrides()
    {
#if !EXVS2_DEV_FILE_OVERRIDES
        // [2026-12-10] Release builds ignore the override file (see DevOverrides): a modified exe always keeps the cab offline
        return Array.Empty<string>();
#else
        lock (_gate)
            try { return File.Exists(OverridePath) ? ReadList(File.ReadAllText(OverridePath)) : Array.Empty<string>(); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
#endif
    }

    public bool DevOverride(string sha) =>
        !string.IsNullOrWhiteSpace(sha) && DevOverrides().Contains(sha, StringComparer.OrdinalIgnoreCase);

    public bool OverrideActiveNow() => DevOverrides().Count > 0;

    static IReadOnlyList<string> ReadList(string json)
    {
        json = json.Trim();
        if (json.Length == 0) return Array.Empty<string>();
        using var doc = JsonDocument.Parse(json);
        JsonElement arr = doc.RootElement;
        if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("sha256", out var a)) arr = a;
        if (arr.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var x in arr.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.String) continue;
            var hex = (x.GetString() ?? "").Trim().ToLowerInvariant();
            if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit)) continue;
            if (!list.Contains(hex)) list.Add(hex);
        }
        return list;
    }

    public static string ShortSha(string sha) => sha.Length >= 16 ? sha[..16] : sha;

    /// <summary>
    /// The folder's cab exe. Unmodified: OK. A local test override: Warn (start allowed, online too). When
    /// <paramref name="requireOfficial"/> (the cab goes online) a missing, unreadable or modified exe blocks. Offline: a modified
    /// exe warns; a missing one says nothing here (a folder with no exe can't start at all). Read only.
    /// </summary>
    public Advice Evaluate(string folder, bool requireOfficial, bool forLaunch = true) =>
        Judge(CabPath(folder), requireOfficial, OfficialCab,
            forLaunch ? LaunchModified : OnlineModified, forLaunch ? LaunchUnreadable : OnlineUnreadable, forLaunch ? LaunchMissing : OnlineMissing);

    /// <summary>The official LM exe at <paramref name="exePath"/>, judged the same way. Only call this when the Client starts that exe.</summary>
    public Advice EvaluateLm(string exePath, bool requireOfficial, bool forLaunch = true) =>
        Judge(exePath, requireOfficial, OfficialLm,
            forLaunch ? LaunchLmModified : OnlineLmModified, forLaunch ? LaunchLmModified : OnlineLmUnreadable, forLaunch ? LaunchMissing : OnlineMissing);

    Advice Judge(string path, bool requireOfficial, Func<string, bool> official, string modified, string unreadable, string missing)
    {
        string? sha = null; var exists = false; var unread = false;
        try
        {
            exists = File.Exists(path);
            if (exists) { sha = CachedFileHash.Sha256(path)?.ToLowerInvariant(); unread = sha is null; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unread = exists; }
        if (!exists)
            return requireOfficial ? new(Kind.Block, missing, null, Missing: true) : new(Kind.Ok, null, null, Missing: true);
        if (unread)
            return requireOfficial ? new(Kind.Block, unreadable, "") : new(Kind.Warn, WarnOfflineModified, "");
        if (official(sha!)) return new(Kind.Ok, null, sha);
        if (DevOverride(sha!)) return new(Kind.Warn, WarnTestOverride, sha);
        if (requireOfficial) return new(Kind.Block, modified, sha);
        return new(Kind.Warn, WarnOfflineModified, sha);
    }
}

/// <summary>
/// Online gate for the game exe, next to <see cref="HookPolicy.BlocksOnline"/> and <see cref="CardReaderPolicy.BlocksOnline"/>.
/// This only looks. Folders without the cab exe are not judged.
/// </summary>
public static class GameExePolicy
{
    /// <summary>Null when every game folder that has the cab exe has an unmodified (or test-override) exe, and the official LM exe the
    /// Client would start (<paramref name="lmExePath"/>, null when it starts none) is fine too. Otherwise the one line to show.</summary>
    public static string? BlocksOnline(GameExeTrust trust, IEnumerable<(string Name, string Path)> folders, string? lmExePath = null)
    {
        string? first = null; var bad = 0;
        foreach (var (_, path) in folders)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
            if (!File.Exists(GameExeTrust.CabPath(path))) continue;
            var ev = trust.Evaluate(path, requireOfficial: true, forLaunch: false);
            if (ev.Kind != GameExeTrust.Kind.Block) continue;
            bad++;
            first ??= ev.Message;
        }
        if (bad > 1) return GameExeTrust.OnlineFolders;
        if (bad == 1) return first;
        return LmBlocksOnline(trust, lmExePath);
    }

    /// <summary>The line for the official LM exe, or null when it is fine, absent, or the Client starts none.</summary>
    public static string? LmBlocksOnline(GameExeTrust trust, string? lmExePath)
    {
        if (string.IsNullOrWhiteSpace(lmExePath) || !File.Exists(lmExePath)) return null;
        var ev = trust.EvaluateLm(lmExePath, requireOfficial: true, forLaunch: false);
        return ev.Kind == GameExeTrust.Kind.Block ? ev.Message : null;
    }

    /// <summary>One log line about a game exe: a 16-character hash prefix only, never a path.</summary>
    public static string LogLine(string name, string file, GameExeTrust.Advice ev) =>
        $"{name}: {file} {(ev.Sha256 is { Length: > 0 } s ? "SHA-256 " + GameExeTrust.ShortSha(s) + "…" : ev.Missing ? "missing" : "unreadable")}: {ev.Message}";
}
