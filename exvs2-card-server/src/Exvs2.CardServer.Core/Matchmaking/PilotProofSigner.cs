using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-11-24 security audit H1] Card proof for matchmaker /tag calls (exvs2-matchmaking docs/TAG-KEYS.md "Card proof
/// and claim limits"). For each pilot a request acts for that is a card on this Client, the card signs the request
/// with its sign-in key (the same P-256 key as hub card sign-in, derived from the card's owner key), so the
/// matchmaker can tie the pilot to the card instead of to whichever key used it first.
/// <para>Header <c>X-Pilot-Proof: v1.{pilot}.{SPKI b64url}.{unix s}.{nonce}.{ES256 P1363 sig b64url}</c>, comma-joined, at
/// most 4. Signed text: <c>exvs2-tag-pilot-v1\n{pilot}\n{METHOD}\n{path from /tag}\n{unix s}\n{nonce}\n{sha256 hex of body}</c>.</para>
/// <para>Acting pilots are found the way the matchmaker finds them: top-level JSON body properties pilotId, fromPilotId,
/// ownerPilotId and amId, and for routes with a {pilotId} segment the first all-digit path segment after /tag.
/// Older matchmakers ignore the header. A request this Client can't sign (no card, body too big, any error) goes out
/// unsigned, as before.</para>
/// </summary>
public sealed class PilotProofSigner
{
    public const string Header = "X-Pilot-Proof";
    public const string Scheme = "exvs2-tag-pilot-v1";
    public const int MaxBodyBytes = 256 * 1024;
    public const int MaxProofs = 4;
    static readonly string[] ActingProps = { "pilotId", "fromPilotId", "ownerPilotId", "amId" };
    static readonly BigInteger P256N = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", NumberStyles.HexNumber);

    /// <summary>The one the Client's matchmaker HTTP clients use. The card server sets <see cref="CardKeyFor"/> when it starts.</summary>
    public static PilotProofSigner Shared { get; } = new();

    /// <summary>Owner key (32 bytes) of the card with this pilot id on this Client, or null.</summary>
    public Func<uint, byte[]?>? CardKeyFor { get; set; }
    /// <summary>Off: requests go out unsigned.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Matchmaker clock minus this PC's clock, learned from response Date headers (0 until a big skew is seen).</summary>
    public TimeSpan ServerOffset { get; private set; }
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    readonly ConcurrentDictionary<string, ECDsa> _keys = new();

    /// <summary>Wraps a handler so its /tag requests carry card proofs.</summary>
    public static HttpMessageHandler Wrap(HttpMessageHandler inner, PilotProofSigner? signer = null) => new PilotProofHandler(inner, signer ?? Shared);

    /// <summary>The card's sign-in key: P-256, d = HMAC-SHA256(ownerKey, "exvs2-hub-card-key-v1|i") for the first i in range
    /// (the same as the stand-in's CardSignin.CardKey, so the pass id matches hub card sign-in).</summary>
    public static ECDsa CardKey(byte[] ownerKey)
    {
        if (ownerKey is not { Length: 32 }) throw new ArgumentException("a card owner key is 32 bytes");
        for (var i = 0; ; i++)
        {
            var d = HMACSHA256.HashData(ownerKey, Encoding.ASCII.GetBytes($"exvs2-hub-card-key-v1|{i}"));
            var v = new BigInteger(d, isUnsigned: true, isBigEndian: true);
            if (v.IsZero || v >= P256N) continue;
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d });
        }
    }

    public static string B64(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string TagPath(string path)
    {
        var i = path.IndexOf("/tag", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? path : path[i..];
    }

    public static byte[] Text(uint pilot, string method, string path, long unix, string nonce, string bodySha256Hex) =>
        Encoding.UTF8.GetBytes($"{Scheme}\n{pilot}\n{method.ToUpperInvariant()}\n{TagPath(path)}\n{unix}\n{nonce}\n{bodySha256Hex.ToLowerInvariant()}");

    public static string Make(ECDsa key, uint pilot, string method, string path, long unix, string nonce, string bodySha256Hex)
    {
        var spki = key.ExportSubjectPublicKeyInfo();
        var sig = key.SignData(Text(pilot, method, path, unix, nonce, bodySha256Hex), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"v1.{pilot}.{B64(spki)}.{unix}.{nonce}.{B64(sig)}";
    }

    public static string NewNonce() => B64(RandomNumberGenerator.GetBytes(18));

    /// <summary>Pilots a /tag request acts for (see the class remarks). Not a /tag path: none.</summary>
    public static List<uint> ActingPilots(string path, ReadOnlySpan<byte> body)
    {
        var list = new List<uint>();
        var tp = TagPath(path);
        if (!tp.StartsWith("/tag", StringComparison.OrdinalIgnoreCase)) return list;
        foreach (var seg in tp.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            if (seg.Length is > 0 and <= 10 && seg.All(char.IsAsciiDigit) && uint.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p != 0)
            { list.Add(p); break; }
        if (body.Length > 0 && body.Length <= MaxBodyBytes)
        {
            try
            {
                var r = new Utf8JsonReader(body);
                using var doc = JsonDocument.ParseValue(ref r);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!ActingProps.Any(a => string.Equals(a, prop.Name, StringComparison.OrdinalIgnoreCase))) continue;
                        uint? v = prop.Value.ValueKind switch
                        {
                            JsonValueKind.Number when prop.Value.TryGetUInt32(out var n) => n,
                            JsonValueKind.String when uint.TryParse(prop.Value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n2) => n2,
                            _ => null,
                        };
                        if (v is uint pv && pv != 0) list.Add(pv);
                    }
            }
            catch (JsonException) { }
        }
        return list.Distinct().ToList();
    }

    /// <summary>The header value for this request, or null when no acting pilot is a card here.</summary>
    public string? ProofFor(string method, string path, byte[] body)
    {
        if (!Enabled || CardKeyFor is not { } lookup || body.Length > MaxBodyBytes) return null;
        var pilots = ActingPilots(path, body);
        if (pilots.Count == 0) return null;
        var hash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var unix = (Now() + ServerOffset).ToUnixTimeSeconds();
        var proofs = new List<string>();
        foreach (var p in pilots)
        {
            if (proofs.Count >= MaxProofs) break;
            byte[]? owner;
            try { owner = lookup(p); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { owner = null; }
            if (owner is not { Length: 32 }) continue;
            var key = _keys.GetOrAdd(Convert.ToHexString(SHA256.HashData(owner)), _ => CardKey(owner));
            if (_keys.Count > 4096) _keys.Clear();
            proofs.Add(Make(key, p, method, path, unix, NewNonce(), hash));
        }
        return proofs.Count == 0 ? null : string.Join(",", proofs);
    }

    /// <summary>Learns the matchmaker's clock from a response Date header. True when the offset changed by over 60 s.</summary>
    public bool NoteServerDate(DateTimeOffset? date)
    {
        if (date is not { } d) return false;
        var off = d - Now();
        if (off.Duration() < TimeSpan.FromSeconds(30)) off = TimeSpan.Zero;
        var changed = (off - ServerOffset).Duration() > TimeSpan.FromSeconds(60);
        ServerOffset = off;
        return changed;
    }

    /// <summary>X-Tag-Key values the matchmaker sends when a card proof was missing or invalid (not a key rejection).</summary>
    public static bool IsProofRefusal(string? tagKeyHeader) => tagKeyHeader is "proof-required" or "proof-invalid";
}

/// <summary>Adds <see cref="PilotProofSigner.Header"/> to /tag requests, and retries once when the matchmaker's clock is
/// far from this PC's.</summary>
public sealed class PilotProofHandler(HttpMessageHandler inner, PilotProofSigner signer) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? path = request.RequestUri is { } u ? Uri.UnescapeDataString(u.AbsolutePath) : null;
        if (path is null || !signer.Enabled || signer.CardKeyFor is null || !PilotProofSigner.TagPath(path).StartsWith("/tag", StringComparison.OrdinalIgnoreCase)
            || request.Headers.Contains(PilotProofSigner.Header))
            return await base.SendAsync(request, ct);

        byte[] body = Array.Empty<byte>();
        if (request.Content is { } c)
        {
            body = await c.ReadAsByteArrayAsync(ct);
            var copy = new ByteArrayContent(body);
            foreach (var h in c.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            request.Content = copy;
        }
        string? proof = null;
        try { proof = signer.ProofFor(request.Method.Method, path, body); }
        catch (CryptographicException) { }
        if (proof is null) return await base.SendAsync(request, ct);
        request.Headers.TryAddWithoutValidation(PilotProofSigner.Header, proof);
        var resp = await base.SendAsync(request, ct);
        var clockMoved = signer.NoteServerDate(resp.Headers.Date);
        if (resp.StatusCode == HttpStatusCode.Forbidden && clockMoved
            && resp.Headers.TryGetValues("X-Tag-Key", out var tk) && tk.FirstOrDefault() == "proof-invalid")
        {
            // signed with this PC's clock, which is far off: once more with the matchmaker's
            var again = signer.ProofFor(request.Method.Method, path, body);
            if (again is null) return resp;
            var retry = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            foreach (var h in request.Headers) if (h.Key != PilotProofSigner.Header) retry.Headers.TryAddWithoutValidation(h.Key, h.Value);
            foreach (var o in request.Options) ((IDictionary<string, object?>)retry.Options)[o.Key] = o.Value;   // keeps a public-read mark
            retry.Headers.TryAddWithoutValidation(PilotProofSigner.Header, again);
            if (request.Content is { } rc)
            {
                var copy = new ByteArrayContent(body);
                foreach (var h in rc.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
                retry.Content = copy;
            }
            resp.Dispose();
            return await base.SendAsync(retry, ct);
        }
        return resp;
    }
}
