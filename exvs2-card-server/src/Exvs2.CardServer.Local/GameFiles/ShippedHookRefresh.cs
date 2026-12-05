using System.Security.Cryptography;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05 0.1.0-pre.4] An in-app Client update replaces only the program files, so a Client updated from an older build
/// still has the older official hook in its hook folder. Release builds carry a copy of their own hook DLL; on start this puts
/// it in the hook folder when the folder has no hook or an older official one. A hook this build doesn't know (a test or custom
/// DLL) is never replaced, and the copy is used only when its SHA-256 matches <see cref="ExeFingerprints.CurrentHookDllSha256"/>.
/// The replaced files are kept in the data folder (backups/hook-folder/&lt;time&gt;). Never throws.
/// </summary>
public static class ShippedHookRefresh
{
    public const string ResourceName = "shipped-hook/XINPUT9_1_0.dll";

    public static byte[]? BuiltInCopy()
    {
        try
        {
            using var s = typeof(ShippedHookRefresh).Assembly.GetManifestResourceStream(ResourceName);
            if (s is null) return null;
            using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException) { return null; }
    }

    /// <summary>Uses this build's copy and hook list. Returns a log line when it did (or couldn't do) something; null when nothing was needed.</summary>
    public static string? Run(string hookDir, string backupRoot) =>
        Run(hookDir, backupRoot, BuiltInCopy(), ExeFingerprints.CurrentHookDllSha256,
            ExeFingerprints.KnownHookDllSha256.Concat(ExeFingerprints.RetiredHookDllSha256).ToArray(), HookDllSettings.ShippedHookLabel);

    public static string? Run(string hookDir, string backupRoot, byte[]? copy, string wantSha, IReadOnlyCollection<string> replaceable, string label)
    {
        if (copy is null || copy.Length == 0) return null;
        if (!Convert.ToHexString(SHA256.HashData(copy)).Equals(wantSha, StringComparison.OrdinalIgnoreCase))
            return "The built-in hook copy doesn't match this build's hook, so the hook folder was left as it is.";
        var dll = Path.Combine(hookDir, ExeFingerprints.HookDllName);
        string? have;
        try { have = File.Exists(dll) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (have is not null && have.Equals(wantSha, StringComparison.OrdinalIgnoreCase)) return null;
        if (have is not null && !replaceable.Any(r => r.Equals(have, StringComparison.OrdinalIgnoreCase))) return null;
        try
        {
            Directory.CreateDirectory(hookDir);
            if (have is not null)
            {
                var keep = Path.Combine(backupRoot, "backups", "hook-folder", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(keep);
                foreach (var n in new[] { ExeFingerprints.HookDllName, "VERSION.txt", "SHA256" })
                    if (File.Exists(Path.Combine(hookDir, n))) File.Copy(Path.Combine(hookDir, n), Path.Combine(keep, n), true);
            }
            var tmp = dll + ".new";
            File.WriteAllBytes(tmp, copy);
            File.Move(tmp, dll, true);
            File.WriteAllText(Path.Combine(hookDir, "VERSION.txt"), label + Environment.NewLine);
            File.WriteAllText(Path.Combine(hookDir, "SHA256"), wantSha.ToLowerInvariant() + Environment.NewLine);
            return have is null ? $"The hook folder had no hook, so this build's hook ({label}) was put there."
                                : $"The hook folder had an older hook, so it was updated to {label}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return "The hook folder couldn't be updated (" + ex.Message + "). Download the full Client package to get the current hook."; }
    }
}
