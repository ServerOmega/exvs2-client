using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-06 card reader allowlist, Phase 1] The same idea as <see cref="HookTrust"/>, for the folder's <c>bngrw.dll</c> (the
/// loader and card reader the game starts with). A SHA-256 on <see cref="ExeFingerprints.KnownCardDllSha256"/> is supported for online
/// play. A SHA-256 listed in <c>data/dev-cardreader-override.json</c> is a local test override: it may go online, and the Client does
/// not call it supported. Off when the file is missing or empty.
/// Offline and local play always start. An unsupported or missing file blocks online play only.
/// This type only reads: it never writes, replaces, renames, backs up or deletes any file in a game folder, and it never opens
/// <c>card.ini</c>, the card store or <c>bngrw_orig.dll</c>. A swap the player asks for is <see cref="CardReaderSwap"/> (the Client still never ships a bngrw.dll).
/// </summary>
public sealed class CardReaderTrust(string dataDir, IReadOnlyCollection<string>? supported = null)
{
    public const string FileName = "bngrw.dll";
    public const string OverrideFileName = "dev-cardreader-override.json";

    /// <summary>Banner and "use this server" refusal for one folder whose file isn't supported.</summary>
    public const string OnlineUnsupported =
        "Online play is off: this folder's bngrw.dll isn't a supported one. Offline play still works. Put a supported bngrw.dll in this folder to play online.";

    /// <summary>Same, for a folder with no bngrw.dll at all.</summary>
    public const string OnlineMissing =
        "Online play is off: this folder has no bngrw.dll. Offline play still works. Put a supported bngrw.dll in this folder to play online.";

    /// <summary>Same, when more than one game folder has a problem.</summary>
    public const string OnlineFolders =
        "Online play is off: some game folders have a bngrw.dll that isn't supported. Offline play still works. Put a supported bngrw.dll in each folder to play online.";

    /// <summary>Receipt for a cab that was going online and was not started.</summary>
    public const string LaunchUnsupported =
        "Not started: this folder's bngrw.dll isn't a supported one, so online play is off. Put a supported bngrw.dll in this folder to play online.";

    public const string LaunchMissing =
        "Not started: this folder has no bngrw.dll, so online play is off. Put a supported bngrw.dll in this folder to play online.";

    /// <summary>Warning on an offline start with a file that isn't supported (the start still goes ahead).</summary>
    public const string WarnOfflineUnsupported =
        "Started with a bngrw.dll that isn't supported. Offline play works; online play stays off until a supported one is in this folder.";

    /// <summary>Warning on a start with a local test override (the start still goes ahead, online included).</summary>
    public const string WarnTestOverride = "Started with a test bngrw.dll. This is for local testing only.";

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

    /// <summary>Lowercase hex SHA-256 of the folder's bngrw.dll; null when it isn't there or can't be read.</summary>
    public static string? HashOf(string folder)
    {
        try
        {
            var p = Path.Combine(folder, FileName);
            return File.Exists(p) ? GameDlls.CardSha256(folder)?.ToLowerInvariant() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A build on the built-in list (shared by every Client). Test overrides are not supported builds. <c>supported</c> in the
    /// constructor replaces the built-in list (tests only).</summary>
    public bool Supported(string sha) =>
        !string.IsNullOrWhiteSpace(sha) && (supported ?? ExeFingerprints.KnownCardDllSha256).Contains(sha, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every supported bngrw.dll SHA-256 on the allow list (test overrides are not included), as uppercase hex. The Client never ships this file.</summary>
    public IReadOnlyList<string> SupportedHashes() => IntegrityHashCompare.HexList(supported ?? ExeFingerprints.KnownCardDllSha256);

    /// <summary>SHA-256 values in <c>data/dev-cardreader-override.json</c> (a JSON array, or an object with a "sha256" array). Off by default.
    /// [2026-12-10] Always empty in a Release build: only dev builds read the file (<see cref="DevOverrides"/>).</summary>
    public IReadOnlyList<string> DevOverrides()
    {
#if !EXVS2_DEV_FILE_OVERRIDES
        // [2026-12-10] Release builds ignore the override file (see DevOverrides)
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

    /// <summary>Supported or a local test override: may go online.</summary>
    public bool MayGoOnline(string sha) => Supported(sha) || DevOverride(sha);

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
    /// A supported file: OK. A local test override: Warn (start allowed, online too). When <paramref name="requireSupported"/> (the cab
    /// goes online) a missing, unreadable or unknown file blocks. Offline: an unknown file warns; a missing one says nothing here, because
    /// <see cref="CardReaderCheck"/> already names it. Read only.
    /// </summary>
    public Advice Evaluate(string folder, bool requireSupported, bool forLaunch = true)
    {
        string? sha = null; var exists = false; var unreadable = false;
        try
        {
            exists = File.Exists(Path.Combine(folder, FileName));
            if (exists) { sha = GameDlls.CardSha256(folder)?.ToLowerInvariant(); unreadable = sha is null; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = exists; }
        if (!exists)
            return requireSupported ? new(Kind.Block, forLaunch ? LaunchMissing : OnlineMissing, null, Missing: true) : new(Kind.Ok, null, null, Missing: true);
        if (unreadable)
            return requireSupported ? new(Kind.Block, forLaunch ? LaunchUnsupported : OnlineUnsupported, "") : new(Kind.Warn, WarnOfflineUnsupported, "");
        if (Supported(sha!)) return new(Kind.Ok, null, sha);
        if (DevOverride(sha!)) return new(Kind.Warn, WarnTestOverride, sha);
        if (requireSupported) return new(Kind.Block, forLaunch ? LaunchUnsupported : OnlineUnsupported, sha);
        return new(Kind.Warn, WarnOfflineUnsupported, sha);
    }
}

/// <summary>
/// Online gate for the card reader, next to <see cref="HookPolicy.BlocksOnline"/>. The hook is checked first (it can repair itself);
/// this only looks. Folders without the cab exe are not judged.
/// </summary>
public static class CardReaderPolicy
{
    /// <summary>Null when every game folder that has the cab exe has a supported (or test-override) bngrw.dll. Otherwise the one line to show.</summary>
    public static string? BlocksOnline(CardReaderTrust trust, IEnumerable<(string Name, string Path)> folders)
    {
        string? first = null; var bad = 0;
        foreach (var (_, path) in folders)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
            if (!File.Exists(System.IO.Path.Combine(path, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe))) continue;
            var ev = trust.Evaluate(path, requireSupported: true, forLaunch: false);
            if (ev.Kind != CardReaderTrust.Kind.Block) continue;
            bad++;
            first ??= ev.Message;
        }
        if (bad == 0) return null;
        return bad > 1 ? CardReaderTrust.OnlineFolders : first;
    }

    /// <summary>One log line about a folder's bngrw.dll: a 16-character hash prefix only, never a path or card id.</summary>
    public static string LogLine(string folderName, CardReaderTrust.Advice ev) =>
        $"{folderName}: bngrw.dll {(ev.Sha256 is { Length: > 0 } s ? "SHA-256 " + CardReaderTrust.ShortSha(s) + "…" : ev.Missing ? "missing" : "unreadable")}: {ev.Message}";
}
