using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// Installs the bundled hook (when the cab is not running) and decides whether online play may start.
/// Official = a known hook SHA-256 or the compiled hook this Client shipped. Operator-approved hashes do not count.
/// </summary>
public static class HookPolicy
{
    /// <summary>
    /// Tries AutoInstall + ini backfill on folders that are not running, then returns a block message if any
    /// folder that has the cab exe still lacks an official hook. Null means online play is allowed.
    /// </summary>
    public static string? BlocksOnline(HookDllSettings installer, HookTrust trust, IEnumerable<(string Name, string Path)> folders)
    {
        var checkedOne = false;
        string? unofficial = null;
        var missing = 0;
        foreach (var (_, path) in folders)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
            if (!File.Exists(Path.Combine(path, ExactExeRunningCheck.CabExe))) continue;
            checkedOne = true;
            if (!installer.FolderIsRunning(path) && installer.HasShipped)
            {
                try { installer.AutoInstall(path, trust: trust); }
                catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
            }
            var ev = trust.Evaluate(path, requireOfficial: true, forLaunch: false);
            if (ev.Kind != HookTrust.Kind.Block) continue;
            if (ev.Sha256 is null) missing++;
            unofficial ??= ev.Message;
        }
        if (!checkedOne)
            return installer.HasShipped ? null : HookTrust.OnlineNotShipped;
        if (unofficial is null) return null;
        if (missing > 1) return HookTrust.OnlineFolders;
        return unofficial;
    }

    /// <summary>
    /// [2026-12-02 version compatibility] The version text and netcode protocol window this Client reports for the hooks in its game
    /// folders. A build's protocol comes from the signed allowed-hooks list, else from HOOK.json next to the shipped DLL; a test-hook
    /// override or a build with no protocol is "unknown" (0), which a matchmaker treats as "no claim". Several different builds report
    /// the overlap of their windows and the lowest protocol (<see cref="Update.HookNetReport.Conflict"/> when they can't overlap).
    /// </summary>
    public static Update.HookNetReport NetReport(HookTrust trust, IEnumerable<string> folders, string shippedDir)
    {
        var shipped = Update.ShippedHookInfo.Read(shippedDir);
        var builds = new List<(string Version, Update.HookNet Net)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in folders)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var sha = HookTrust.CachedHashOf(Path.Combine(path, ExeFingerprints.HookDllName));
                if (sha is null || !(trust.Official(sha) || trust.DevOverride(sha)) || !seen.Add(sha)) continue;
                if (trust.Allowed?.Find(sha) is { Revoked: false } e) builds.Add((e.Version, e.Net));
                else if (shipped.Sha256 is not null && shipped.Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase)) builds.Add((shipped.Version ?? "", shipped.Net));
                else builds.Add((trust.DevOverride(sha) && !trust.Official(sha) ? "test" : "", Update.HookNet.Unknown));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (builds.Count == 0) return Update.HookNetReport.None;
        var (net, conflict) = Update.HookNet.Combine(builds.Select(b => b.Net));
        var vers = builds.Select(b => b.Version).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
        var ver = Update.AllowedHooks.Clean(string.Join("+", vers));
        if (ver.Length == 0 && vers.Count > 1) ver = "mixed";
        return new(ver, net, conflict);
    }

    /// <summary>Comma-separated official or test-hook-override SHA-256 values currently in the given game folders (for the matchmaker header).</summary>
    public static string? OfficialFingerprints(HookTrust trust, IEnumerable<string> folders)
    {
        var hashes = new List<string>();
        foreach (var path in folders)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var sha = HookTrust.CachedHashOf(Path.Combine(path, ExeFingerprints.HookDllName));
                if (sha is not null && (trust.Official(sha) || trust.DevOverride(sha)) && !hashes.Contains(sha, StringComparer.OrdinalIgnoreCase))
                    hashes.Add(sha);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return hashes.Count == 0 ? null : string.Join(",", hashes);
    }

    /// <summary>
    /// The netcode settings fingerprint of every game folder whose hook counts for <see cref="NetReport"/> (official or test override),
    /// so a matchmaker can keep players whose cabs would run different netcode rules apart. Folders without a trusted hook are skipped.
    /// </summary>
    public static NetcodeProfileReport NetcodeReport(HookTrust trust, IEnumerable<string> folders)
    {
        var prints = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in folders)
            if (NetcodeOfFolder(trust, path) is { } fp) prints.Add(fp);
        return prints.Count == 0 ? NetcodeProfileReport.None : new NetcodeProfileReport(prints.ToList());
    }

    /// <summary>The netcode settings fingerprint of one game folder, or null when its hook isn't official or a test override
    /// (or the folder can't be read). This is what a card at that folder's cab reports.</summary>
    public static string? NetcodeOfFolder(HookTrust trust, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var sha = HookTrust.CachedHashOf(Path.Combine(path, ExeFingerprints.HookDllName));
            if (sha is null || !(trust.Official(sha) || trust.DevOverride(sha))) return null;
            return NetcodeFingerprint.OfFolder(path, sha);   // [0.1.0-pre.7] an older hook counts as ExactMath off
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
