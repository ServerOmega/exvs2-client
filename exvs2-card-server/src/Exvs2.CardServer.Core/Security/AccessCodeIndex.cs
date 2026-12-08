using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Core.Security;

/// <summary>
/// [2026-11-19] Access-code-only card sign-in (like the previous card server). The access code is never stored: the
/// database keeps HMAC-SHA256(K, "exvs2-access-index-v1|" + code) where K is a random 32-byte key in its own file next
/// to the database (card-access.key), so a copy of the database alone can't be used to test codes. Filled when a card
/// is imported, registered or inserted on a cab, and on a sign-in with the card's card.ini on this PC.
/// </summary>
public sealed class AccessCodeIndex
{
    public const string FileName = "card-access.key";
    private readonly byte[] _key;

    public AccessCodeIndex(byte[] key) { if (key.Length != 32) throw new ArgumentException("The access index key is 32 bytes."); _key = (byte[])key.Clone(); }

    /// <summary>Loads the key file, creating it (random, owner-only where the OS supports it) the first time.</summary>
    public static AccessCodeIndex ForDirectory(string dir)
    {
        var file = Path.Combine(dir, FileName);
        if (File.Exists(file))
        {
            var b = File.ReadAllBytes(file);
            if (b.Length == 32) return new AccessCodeIndex(b);
            throw new InvalidDataException($"{FileName} is damaged (expected 32 bytes).");
        }
        Directory.CreateDirectory(dir);
        var key = RandomNumberGenerator.GetBytes(32);
        var tmp = file + ".tmp";
        File.WriteAllBytes(tmp, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try { File.Move(tmp, file, overwrite: false); }
        catch (IOException) { File.Delete(tmp); return ForDirectory(dir); }   // another thread made it first
        return new AccessCodeIndex(key);
    }

    /// <summary>A short public fingerprint of the key (not the key and not usable to test codes). Two databases with the
    /// same fingerprint share the key, so their access hashes can be copied between them.</summary>
    public string KeyId => Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes("exvs2-access-index-key-id-v1"))).ToLowerInvariant()[..16];

    /// <summary>The key file's index when the file already exists; null otherwise (never creates one).</summary>
    public static AccessCodeIndex? IfPresent(string dir)
    {
        var file = Path.Combine(dir, FileName);
        return File.Exists(file) ? ForDirectory(dir) : null;
    }

    /// <summary>Null for an empty code.</summary>
    public string? Hash(string? accessCode)
    {
        var ac = CardKeys.Normalize(accessCode);
        if (ac.Length == 0) return null;
        return Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes("exvs2-access-index-v1|" + ac))).ToLowerInvariant();
    }
}
