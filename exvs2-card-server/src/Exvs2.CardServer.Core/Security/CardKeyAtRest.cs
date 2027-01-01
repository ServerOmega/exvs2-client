using System.Security.Cryptography;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Core.Security;

/// <summary>AES-GCM wrap for card owner keys stored in cardserver.db. Legacy 32-byte plaintext keys still load.</summary>
public static class CardKeyAtRest
{
    public const string KeyFileName = "card-keys.key";
    const byte Version = 1;
    const int NonceLen = 12, TagLen = 16, PlainLen = 32;

    public static byte[] Protect(string dataDir, byte[] plain)
    {
        if (plain.Length != PlainLen) return plain;
        var key = LoadOrCreate(dataDir);
        var nonce = RandomNumberGenerator.GetBytes(NonceLen);
        var cipher = new byte[PlainLen];
        var tag = new byte[TagLen];
        using var aes = new AesGcm(key, TagLen);
        aes.Encrypt(nonce, plain, cipher, tag);
        var packed = new byte[1 + NonceLen + TagLen + PlainLen];
        packed[0] = Version;
        Buffer.BlockCopy(nonce, 0, packed, 1, NonceLen);
        Buffer.BlockCopy(tag, 0, packed, 1 + NonceLen, TagLen);
        Buffer.BlockCopy(cipher, 0, packed, 1 + NonceLen + TagLen, PlainLen);
        return packed;
    }

    public static byte[] Unprotect(string dataDir, byte[] stored)
    {
        if (stored.Length == PlainLen) return stored;
        if (stored.Length != 1 + NonceLen + TagLen + PlainLen || stored[0] != Version)
            throw new CryptographicException("The stored card key is not valid.");
        var key = LoadOrCreate(dataDir);
        var nonce = stored.AsSpan(1, NonceLen);
        var tag = stored.AsSpan(1 + NonceLen, TagLen);
        var cipher = stored.AsSpan(1 + NonceLen + TagLen, PlainLen);
        var plain = new byte[PlainLen];
        using var aes = new AesGcm(key, TagLen);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }

    public static bool IsLegacy(byte[] stored) => stored.Length == PlainLen;

    static byte[] LoadOrCreate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, KeyFileName);
        if (File.Exists(path))
        {
            var b = File.ReadAllBytes(path);
            if (b.Length == 32) return b;
            throw new InvalidDataException(KeyFileName + " is damaged.");
        }
        var key = RandomNumberGenerator.GetBytes(32);
        OwnerOnlyFile.WriteAllBytes(path, key);
        return File.Exists(path) ? File.ReadAllBytes(path) : key;
    }
}
