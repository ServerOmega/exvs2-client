using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.AdminProto.Http;

/// <summary>
/// Card-owner proof (docs/ADMIN-API.md §2). Everything is derived from the card's own keys, which the owner's launcher
/// reads from card.ini and this server already stores. The raw access code and chip id never travel.
/// <list type="bullet">
/// <item>card key K = HMAC-SHA256(key: accessCode, msg: "exvs2-card-owner-key-v1|" + chipId), both trimmed and upper-cased</item>
/// <item>lookup = base64url(first 16 bytes of HMAC(K, "exvs2-card-lookup-v1"))</item>
/// <item>proof = HMAC(K, "exvs2-card-proof-v1|serverId|challengeId|nonce|clientNonce")</item>
/// <item>session key = HMAC(K, "exvs2-card-session-v1|serverId|challengeId|nonce|clientNonce")</item>
/// <item>request sig = HMAC(sessionKey, "EXVS2-CARD-REQ-v1\nMETHOD\nrawTarget\nts\nnonce\nsha256hex(body)")</item>
/// <item>response sig = HMAC(sessionKey, "EXVS2-CARD-RES-v1\nstatus\nrequestNonce\nsha256hex(body)")</item>
/// </list>
/// </summary>
public static class OwnerCrypto
{
    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);
    private static string Norm(string s) => (s ?? "").Trim().ToUpperInvariant();

    public static byte[] CardKey(string accessCode, string chipId) =>
        HMACSHA256.HashData(U(Norm(accessCode)), U("exvs2-card-owner-key-v1|" + Norm(chipId)));

    public static string Lookup(byte[] cardKey) => B64Url(HMACSHA256.HashData(cardKey, U("exvs2-card-lookup-v1")).AsSpan(0, 16));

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
