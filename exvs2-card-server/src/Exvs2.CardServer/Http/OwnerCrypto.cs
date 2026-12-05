using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Http;

/// <summary>
/// Card-owner proof (docs/ADMIN-API.md §2), carried over from the admin API prototype. Everything is derived from
/// the card key K (see Core.Security.CardKeys), which the owner's launcher derives from card.ini and this server
/// stores in place of the raw values.
/// </summary>
public static class OwnerCrypto
{
    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

    private static string Ctx(string serverId, string challengeId, string nonce, string clientNonce) =>
        serverId + "|" + challengeId + "|" + nonce + "|" + clientNonce;

    public static byte[] Proof(byte[] cardKey, string serverId, string challengeId, string nonce, string clientNonce) =>
        HMACSHA256.HashData(cardKey, U("exvs2-card-proof-v1|" + Ctx(serverId, challengeId, nonce, clientNonce)));

    public static byte[] SessionKey(byte[] cardKey, string serverId, string challengeId, string nonce, string clientNonce) =>
        HMACSHA256.HashData(cardKey, U("exvs2-card-session-v1|" + Ctx(serverId, challengeId, nonce, clientNonce)));

    public static string RequestString(string method, string rawTarget, long ts, string nonce, string bodySha256Hex) =>
        "EXVS2-CARD-REQ-v1\n" + method.ToUpperInvariant() + "\n" + rawTarget + "\n" + ts + "\n" + nonce + "\n" + bodySha256Hex;

    public static string ResponseString(int status, string requestNonce, string bodySha256Hex) =>
        "EXVS2-CARD-RES-v1\n" + status + "\n" + requestNonce + "\n" + bodySha256Hex;

    public static string Sign(byte[] key, string text) => B64Url(HMACSHA256.HashData(key, U(text)));

    public static bool SameB64(string? given, byte[] expected)
    {
        var g = FromB64Url(given);
        return g is not null && g.Length == expected.Length && CryptographicOperations.FixedTimeEquals(g, expected);
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static string RandomB64(int bytes) => B64Url(RandomNumberGenerator.GetBytes(bytes));
    public static string B64Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromB64Url(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 200) return null;
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }
}
