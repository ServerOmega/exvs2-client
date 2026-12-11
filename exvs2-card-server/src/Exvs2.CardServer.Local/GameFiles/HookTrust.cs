using System.Security.Cryptography;
using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// Hook DLL check before a cab starts, and before the Client goes online. The game loads any
/// <c>XINPUT9_1_0.dll</c> next to the exe. A known hook SHA-256 or the DLL shipped with this Client
/// is official (required for online play and matchmaking). An operator-approved hash in
/// <c>data/hook-approved.json</c> is trusted for local/offline launch only — it does not unlock
/// online play. A SHA-256 listed in <c>data/dev-hook-override.json</c> is a local test-hook override:
/// it may go online and Play will not replace that DLL, but it is not official. Off when the file is
/// missing or empty. A missing or unofficial hook blocks online; offline and local play can start with a warning.
/// </summary>
public sealed class HookTrust(string dataDir, Func<string?>? shippedDll = null)
{
    public const string UnknownPrefix = "Not started: its XINPUT9_1_0.dll isn't a known EXVS2 hook";

    public const string OnlineLaunchMissing =
        "Not started: online play needs the EXVS2 hook in this folder. Close any running game there, then start again so the Client can install it.";

    public const string OnlineLaunchUnofficialPrefix = "Not started: this folder's XINPUT9_1_0.dll isn't an approved EXVS2 hook";

    public const string WarnOfflineMissing =
        "Started without the EXVS2 hook. Offline play is allowed; online play will be blocked until the hook is installed.";

    public const string WarnOfflineUnofficialPrefix = "Started with an unapproved hook DLL";

    public const string OnlineMissing =
        "Online play needs the EXVS2 hook in this folder. The Client couldn't install the bundled hook (close the game if it's running, then try again).";

    public const string OnlineUnofficialPrefix = "Online play needs an approved EXVS2 hook. This folder's XINPUT9_1_0.dll isn't one";

    public const string OnlineFolders =
        "Online play needs the EXVS2 hook in every game folder. Install it from Exe patches, or close any running cab so the Client can install it.";

    public const string OnlineNotShipped =
        "This Client has no bundled hook DLL, so it can't go online. Use a release or package that includes the hook.";

    public const string WarnTestHookPrefix = "Started with a test hook";

    public const string OverrideActive =
        "A test hook override is active (data/dev-hook-override.json). Hashes listed there may go online, and Play will not replace a cab hook whose SHA-256 is on that list.";

    public const string OverrideFileName = "dev-hook-override.json";

    /// <summary>A launch receipt that was held back because the folder's hook DLL is not a known or approved build.</summary>
    public static bool IsUnknownHoldback(bool started, string? message)
        => !started && message is not null && message.StartsWith(UnknownPrefix, StringComparison.Ordinal);

    public enum Kind { Ok, Warn, Block }
    public sealed record Advice(Kind Kind, string? Message, string? Sha256);

    private readonly object _gate = new();
    private string FilePath => Path.Combine(dataDir, "hook-approved.json");
#if EXVS2_DEV_FILE_OVERRIDES
    private string OverridePath => Path.Combine(dataDir, OverrideFileName);
#endif

    public static string? HashOf(string path)
    {
        if (!File.Exists(path)) return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>
    /// [2026-12-07] <see cref="HashOf"/> for reports that repeat every few seconds (presence, the hook fingerprints and netcode keys sent to
    /// matchmakers): the same lowercase SHA-256, but read again only when the file's size or write time changes (the shared
    /// <see cref="CachedFileHash"/> memo that the exe, bngrw.dll and lmgrw.dll already use). Never for a launch or integrity decision,
    /// which keep reading the file.
    /// </summary>
    public static string? CachedHashOf(string path)
    {
        var p = CachedFileHash.Probe(path);
        if (p is null) return null;
        return p.Value.TooBig ? HashOf(path) : p.Value.Sha;
    }

    public IReadOnlyList<string> Approved()
    {
        lock (_gate)
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? new() : new(); }
            catch (JsonException) { return Array.Empty<string>(); }
    }

    /// <summary>Known hook builds, the DLL shipped with this Client, a test-hook override, or an operator-approved hash (local/offline only).</summary>
    public bool Trusted(string sha)
    {
        if (Official(sha) || DevOverride(sha)) return true;
        return Approved().Contains(sha, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>SHA-256 values listed in <c>data/dev-hook-override.json</c>. Empty when the file is missing, empty, or unreadable. Off by default.
    /// [2026-12-10] Always empty in a Release build: only dev builds read the file (<see cref="DevOverrides"/>).</summary>
    public IReadOnlyList<string> DevOverrides()
    {
#if !EXVS2_DEV_FILE_OVERRIDES
        // [2026-12-10] Release builds ignore the override file (see DevOverrides)
        return Array.Empty<string>();
#else
        lock (_gate)
            try { return File.Exists(OverridePath) ? ReadOverrideList(File.ReadAllText(OverridePath)) : Array.Empty<string>(); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
#endif
    }

    /// <summary>True when <paramref name="sha"/> is listed in the local test-hook override file.</summary>
    public bool DevOverride(string sha)
        => !string.IsNullOrWhiteSpace(sha) && DevOverrides().Contains(sha, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the override file lists at least one SHA-256.</summary>
    public bool OverrideActiveNow() => DevOverrides().Count > 0;

    static IReadOnlyList<string> ReadOverrideList(string json)
    {
        json = json.Trim();
        if (json.Length == 0) return Array.Empty<string>();
        using var doc = JsonDocument.Parse(json);
        IEnumerable<string>? raw = doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => Strings(doc.RootElement),
            JsonValueKind.Object when doc.RootElement.TryGetProperty("sha256", out var a) => Strings(a),
            _ => null,
        };
        if (raw is null) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var s in raw)
        {
            var hex = s.Trim().ToLowerInvariant();
            if (hex.Length != 64) continue;
            if (!hex.All(char.IsAsciiHexDigit)) continue;
            if (!list.Contains(hex, StringComparer.OrdinalIgnoreCase)) list.Add(hex);
        }
        return list;
    }

    static IEnumerable<string> Strings(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) yield break;
        foreach (var x in el.EnumerateArray())
            if (x.ValueKind == JsonValueKind.String && x.GetString() is { } s) yield return s;
    }

    /// <summary>[2026-12-02] The signed allowed-hooks list (from the update feed or a matchmaker). Null = none held. A build on it is official;
    /// a build the list marks revoked is not, even if it is built in or shipped. dev-hook-override.json is separate and unaffected.</summary>
    public Exvs2.CardServer.Local.Update.AllowedHooksStore? Allowed { get; set; }

    /// <summary>A known hook SHA-256, the compiled hook this Client bundled, or a build on the signed allowed-hooks list (unless revoked there). Operator-approved hashes are not official.</summary>
    public bool Official(string sha)
    {
        if (Allowed is { } al)
        {
            if (al.IsRevoked(sha)) return false;
            if (al.IsAllowed(sha)) return true;
        }
        if (ExeFingerprints.KnownHookDllSha256.Contains(sha, StringComparer.OrdinalIgnoreCase)) return true;
        try { if (shippedDll?.Invoke() is { } s && HashOf(s) is { } h && h.Equals(sha, StringComparison.OrdinalIgnoreCase)) return true; }
        catch (IOException) { }
        return false;
    }

    /// <summary>Every official hook SHA-256 this Client would accept for online play: the built-in allow list, the signed
    /// allowed-hooks list (except revoked builds), and the hook shipped with this Client. Operator-approved local hashes and
    /// test-hook overrides are not included. Uppercase hex.</summary>
    public IReadOnlyList<string> OfficialHashes()
    {
        var raw = new List<string>();
        void Add(string? sha)
        {
            if (!string.IsNullOrWhiteSpace(sha) && Official(sha)) raw.Add(sha);
        }
        foreach (var s in ExeFingerprints.KnownHookDllSha256) Add(s);
        if (Allowed is { } allowed)
            foreach (var h in allowed.Hooks)
                if (!h.Revoked) Add(h.Sha256);
        try { if (shippedDll?.Invoke() is { } p && HashOf(p) is { } h) Add(h); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return IntegrityHashCompare.HexList(raw);
    }

    public static string ShortSha(string sha) => sha.Length >= 16 ? sha[..16] : sha;

    public static string OnlineLaunchUnofficial(string sha)
        => $"{OnlineLaunchUnofficialPrefix} (SHA-256 {ShortSha(sha)}…). Close the cab so the Client can install the hook that came with it.";

    public static string WarnOfflineUnofficial(string sha)
        => $"{WarnOfflineUnofficialPrefix} (SHA-256 {ShortSha(sha)}…). Offline play is allowed; online play will be blocked until the official hook is installed.";

    public static string OnlineUnofficial(string sha)
        => $"{OnlineUnofficialPrefix} (SHA-256 {ShortSha(sha)}…). Close the cab and let the Client install the hook that came with it.";

    public static string WarnTestHook(string sha)
        => $"{WarnTestHookPrefix} (SHA-256 {ShortSha(sha)}…). This override is for local testing only; Play will not replace this DLL.";

    public static string KeptTestHook(string sha)
        => $"Test hook kept (SHA-256 {ShortSha(sha)}…). Play did not replace this DLL.";

    /// <summary>Null when the folder's hook is fine to load (or absent); otherwise the warning and the hash. Used by the Approve UI. Launch uses <see cref="Evaluate"/>.</summary>
    public (string Message, string Sha256)? Check(string folder)
    {
        string? sha;
        try { sha = HashOf(Path.Combine(folder, ExeFingerprints.HookDllName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ($"{UnknownPrefix} (it couldn't be read: {ex.Message}).", ""); }
        if (sha is null || Trusted(sha)) return null;
        return ($"{UnknownPrefix} (SHA-256 {ShortSha(sha)}…). Approve it on the Cabs page only if you know where it came from.", sha);
    }

    /// <summary>
    /// Official hook: OK. A test-hook override: Warn (start is allowed, including online). Online and not official
    /// or overridden: Block. Offline missing or unofficial: Warn (start is allowed). Operator-approved unofficial
    /// hooks still warn offline and block online unless they are also listed in the test-hook override file.
    /// </summary>
    public Advice Evaluate(string folder, bool requireOfficial, bool forLaunch = true)
    {
        string? sha;
        try { sha = HashOf(Path.Combine(folder, ExeFingerprints.HookDllName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (requireOfficial)
                return new(Kind.Block, forLaunch
                    ? $"{OnlineLaunchUnofficialPrefix} (it couldn't be read: {ex.Message})."
                    : $"{OnlineUnofficialPrefix} (it couldn't be read: {ex.Message}).", "");
            return new(Kind.Warn, $"{WarnOfflineUnofficialPrefix} (it couldn't be read: {ex.Message}). Offline play is allowed; online play will be blocked until the official hook is installed.", "");
        }
        if (sha is not null && Official(sha)) return new(Kind.Ok, null, sha);
        if (sha is not null && DevOverride(sha)) return new(Kind.Warn, WarnTestHook(sha), sha);
        if (requireOfficial)
        {
            if (sha is null) return new(Kind.Block, forLaunch ? OnlineLaunchMissing : OnlineMissing, null);
            return new(Kind.Block, forLaunch ? OnlineLaunchUnofficial(sha) : OnlineUnofficial(sha), sha);
        }
        if (sha is null) return new(Kind.Warn, WarnOfflineMissing, null);
        return new(Kind.Warn, WarnOfflineUnofficial(sha), sha);
    }

    /// <summary>Approve the DLL currently in <paramref name="folder"/> for local/offline use only. Returns its hash. This does not make the hook official for online play.</summary>
    public string Approve(string folder)
    {
        var sha = HashOf(Path.Combine(folder, ExeFingerprints.HookDllName)) ?? throw new GameFolderException("That folder has no hook DLL.");
        lock (_gate)
        {
            var all = Approved().ToList();
            if (!all.Contains(sha, StringComparer.OrdinalIgnoreCase)) all.Add(sha);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all));
            File.Move(tmp, FilePath, true);
        }
        return sha;
    }
}
