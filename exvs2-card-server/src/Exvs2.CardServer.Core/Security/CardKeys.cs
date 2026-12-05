using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Core.Security;

/// <summary>
/// Everything this server knows about a card's identity is derived from the two values in the player's card.ini
/// (access code and chip id). The raw values are never stored, logged or exported: the server keeps only the derived
/// card key K. Because the derivation is the same on every server, a card has the same identity (uid, leaderboard key)
/// on every card server and behind every matchmaker. docs/ADMIN-API.md §2, docs/spec/IDENTITY.md.
/// </summary>
public sealed class CardKeys
{
    private CardKeys(byte[] key)
    {
        Key = key;
        Uid = B64Url(Hmac(key, "exvs2-card-lookup-v1").AsSpan(0, 16));
    }

    /// <summary>K = HMAC-SHA256(accessCode, "exvs2-card-owner-key-v1|" + chipId), both trimmed and upper-cased.</summary>
    public byte[] Key { get; }

    /// <summary>Public, stable lookup id of the card (reveals nothing about the card's secrets).</summary>
    public string Uid { get; }

    public static CardKeys Derive(string accessCode, string chipId)
    {
        var ac = Normalize(accessCode);
        var chip = Normalize(chipId);
        if (ac.Length == 0 || chip.Length == 0) throw new ArgumentException("Access code and chip id are required.");
        return new CardKeys(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ac), Encoding.UTF8.GetBytes("exvs2-card-owner-key-v1|" + chip)));
    }

    public static CardKeys FromKey(byte[] key) =>
        key.Length == 32 ? new CardKeys((byte[])key.Clone()) : throw new ArgumentException("A card key is 32 bytes.");

    public static string Normalize(string? s) => (s ?? "").Trim().ToUpperInvariant();

    /// <summary>Opaque per-card key for leaderboards: the same on every card server, so moving servers never duplicates a row.</summary>
    public string LeaderboardKey => Convert.ToHexString(Hmac(Key, "exvs2-leaderboard-v1").AsSpan(0, 16)).ToLowerInvariant();

    /// <summary>[2026-11-22 profiles] Opaque per-card key for shared profiles (32 hex). Separate from the leaderboard key
    /// so a shared profile can't be joined to a leaderboard row; the same on every Client, so it follows the card.</summary>
    public string ProfileKey => Convert.ToHexString(Hmac(Key, "exvs2-profile-v1").AsSpan(0, 16)).ToLowerInvariant();

    /// <summary>Deterministic pilot id candidate in [min, max]; <paramref name="attempt"/> moves to the next candidate on a local collision.</summary>
    public uint PilotIdCandidate(uint min, uint max, int attempt)
    {
        if (max <= min) throw new ArgumentException("Pilot id range is empty.");
        var h = Hmac(Key, "exvs2-pilot-id-v1|" + attempt);
        ulong span = (ulong)max - min + 1;
        return (uint)(min + BinaryPrimitives.ReadUInt64LittleEndian(h) % span);
    }

    /// <summary>Short, non-secret hint for operator lists (derived from the uid, not from the chip id).</summary>
    public string Hint => Uid[..6];

    public static byte[] Hmac(byte[] key, string msg) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(msg));

    public static string B64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
