using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] SHA-256 of a file, kept by size and last-write time so a status poll or presence heartbeat does not
/// read the file again until it changes. Shared with the dev-menu bngrw.dll probe. Never keeps the file's bytes or path
/// in any outbound report (callers send only the hash). Missing, too big, or unreadable = no hash.
/// </summary>
public static class CachedFileHash
{
    public const long MaxBytes = 64L * 1024 * 1024;

    private readonly record struct Entry(long Len, DateTime Stamp, string? Sha, bool? Found, bool TooBig);

    private static readonly ConcurrentDictionary<string, Entry> Memo = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lowercase hex SHA-256, or null when the file is missing, larger than <see cref="MaxBytes"/>, or unreadable.</summary>
    public static string? Sha256(string path, byte[]? lookFor = null)
    {
        try { return Probe(path, lookFor)?.Sha; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Null when the file is missing. <c>Found</c> is set only when <paramref name="lookFor"/> was searched.</summary>
    public static (string? Sha, bool? Found, bool TooBig)? Probe(string path, byte[]? lookFor = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        var stamp = info.LastWriteTimeUtc;
        var len = info.Length;
        if (Memo.TryGetValue(path, out var m) && m.Len == len && m.Stamp == stamp && (lookFor is null || m.Found.HasValue))
            return (m.Sha, m.Found, m.TooBig);
        if (len > MaxBytes)
        {
            var big = new Entry(len, stamp, null, lookFor is null ? null : false, true);
            Memo[path] = big;
            return (big.Sha, big.Found, big.TooBig);
        }
        byte[] bytes;
        // [2026-12-07] shared read (like HookTrust.HashOf always did): a game that has the DLL loaded, or an updater writing next to it, must not make the hash fail
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        bool? found = lookFor is null ? null : bytes.AsSpan().IndexOf(lookFor) >= 0;
        Memo[path] = new(len, stamp, sha, found, false);
        return (sha, found, false);
    }
}

/// <summary>
/// [2026-12-05 hook lock] SHA-256 of the card-reader emulator (<c>bngrw.dll</c>) and the LM library (<c>lmgrw.dll</c>)
/// in a game folder. Uses <see cref="CachedFileHash"/> (the same memo as the dev-menu probe for bngrw.dll).
/// </summary>
public static class GameDlls
{
    public const string CardDllName = "bngrw.dll";
    public const string LmDllName = "lmgrw.dll";

    private static readonly byte[] DevMenuNeedle = Encoding.ASCII.GetBytes(DevMenuSupport.Key);

    /// <summary>SHA-256 of the folder's bngrw.dll, also filling the dev-menu "knows the key" memo in the same read.</summary>
    public static string? CardSha256(string folder) =>
        CachedFileHash.Sha256(Path.Combine(folder, CardDllName), DevMenuNeedle);

    public static string? LmSha256(string folder) =>
        CachedFileHash.Sha256(Path.Combine(folder, LmDllName));
}
