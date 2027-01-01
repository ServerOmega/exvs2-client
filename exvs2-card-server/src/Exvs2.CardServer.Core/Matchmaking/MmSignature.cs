using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>[2026-11-27 plan §6] How strictly the Client checks matchmaker reply signatures.</summary>
public enum MmSigMode { Off, Pin, Require, TrustList }

/// <summary>A key the user chose to trust (Settings → Security). Nothing is preloaded: no servers are hardcoded.</summary>
public sealed class TrustedMatchmaker
{
    public string ServerId { get; set; } = "";
    public string Spki { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>
/// [2026-11-27 plan §6] Signed matchmaker replies, Client side. Every matchmaker request gets a fresh X-MM-Nonce; a
/// server that signs answers with X-MM-Sig (ES256 over method, path, status, time, nonce and both body hashes) and
/// X-MM-Key (its public key, whose hash is its "srv1-…" id).
/// <list type="bullet">
/// <item><b>pin</b> (default): the first signed reply from a server address pins its key (trust on first use). After
/// that, unsigned or wrongly signed replies from that address are refused; a key change is accepted only with a
/// rotation proof from the old key (GET /match/identity). Servers that never sign keep working ("not signed").</item>
/// <item><b>require</b>: unsigned servers are refused too. <b>trust-list</b>: only keys on the user's list.</item>
/// <item><b>off</b>: no checks (and no nonce is sent).</item>
/// </list>
/// The reply size cap applies before any check, so a huge reply is never buffered just to verify it.
/// Until <see cref="Configure"/> runs (tests, tools) the mode is Off.
/// </summary>
public static class MmTrust
{
    public sealed record OriginState(string State, string? ServerId, DateTimeOffset At, string? NewServerId = null, string? NewSpki = null);
    private sealed class FileModel
    {
        public string Mode { get; set; } = "pin";
        public Dictionary<string, Pin> Pins { get; set; } = new();
        public List<TrustedMatchmaker> Trusted { get; set; } = new();
    }
    public sealed class Pin { public string ServerId { get; set; } = ""; public string Spki { get; set; } = ""; public DateTimeOffset FirstSeen { get; set; } }

    private static readonly object Gate = new();
    private static string? _file;
    private static FileModel _m = new() { Mode = "off" };
    private static readonly ConcurrentDictionary<string, OriginState> States = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static Action<string>? Log { get; set; }

    public static MmSigMode Mode { get { lock (Gate) return Parse(_m.Mode); } }
    public static MmSigMode Parse(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "off" => MmSigMode.Off, "require" => MmSigMode.Require, "trust-list" or "trustlist" => MmSigMode.TrustList, _ => MmSigMode.Pin,
    };
    public static string Name(MmSigMode m) => m switch { MmSigMode.Off => "off", MmSigMode.Require => "require", MmSigMode.TrustList => "trust-list", _ => "pin" };

    /// <summary>Load data/matchmaker-trust.json (created with mode "pin" on first start).</summary>
    public static void Configure(string dataDir)
    {
        var f = Path.Combine(dataDir, "matchmaker-trust.json");
        FileModel m;
        try { m = File.Exists(f) ? JsonSerializer.Deserialize<FileModel>(File.ReadAllText(f), Json) ?? new() : new(); }
        catch (JsonException) { m = new(); Log?.Invoke("matchmaker-trust.json was damaged; starting with no pins (mode pin)"); }
        lock (Gate) { _file = f; _m = m; }
        States.Clear();
        Save();
    }

    /// <summary>Back to Off with nothing pinned (tests).</summary>
    public static void Reset() { lock (Gate) { _file = null; _m = new() { Mode = "off" }; } States.Clear(); }

    private static void Save()
    {
        string? f; string text;
        lock (Gate) { f = _file; text = JsonSerializer.Serialize(_m, Json); }
        if (f is null) return;
        try { Security.Secrets.OwnerOnlyFile.WriteAllText(f, text); } catch (IOException) { }
    }

    public static string Origin(Uri u) => (u.Scheme + "://" + u.IdnHost + ":" + u.Port).ToLowerInvariant();

    public static void SetMode(MmSigMode mode) { lock (Gate) _m.Mode = Name(mode); Save(); }
    public static IReadOnlyList<TrustedMatchmaker> Trusted { get { lock (Gate) return _m.Trusted.ToList(); } }
    public static IReadOnlyDictionary<string, Pin> Pins { get { lock (Gate) return new Dictionary<string, Pin>(_m.Pins); } }
    public static IReadOnlyDictionary<string, OriginState> Seen => States;

    /// <summary>Add a key to the trust list (by its SPKI, base64url). Returns its server id, or null if it isn't a P-256 key.</summary>
    public static string? Trust(string spki, string? label)
    {
        var key = B64Url(spki);
        if (key is null || !IsP256(key)) return null;
        var id = IdOf(key);
        lock (Gate)
        {
            _m.Trusted.RemoveAll(t => t.ServerId == id);
            _m.Trusted.Add(new TrustedMatchmaker { ServerId = id, Spki = Url(key), Label = (label ?? "").Trim() is { Length: > 0 and <= 80 } l ? l : id });
        }
        Save();
        return id;
    }
    public static bool Untrust(string serverId) { bool r; lock (Gate) r = _m.Trusted.RemoveAll(t => t.ServerId == serverId) > 0; Save(); return r; }

    /// <summary>The user chose "Accept new key" after a key change without a rotation proof.</summary>
    public static bool AcceptNewKey(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!States.TryGetValue(origin, out var s) || s.NewSpki is null || s.NewServerId is null)
        {
            var alt = States.FirstOrDefault(kv => SameServer(kv.Key, origin) && kv.Value.NewSpki is not null && kv.Value.NewServerId is not null);
            if (alt.Key is null) return false;
            origin = alt.Key;
            s = alt.Value;
        }
        var pin = new Pin { ServerId = s.NewServerId!, Spki = s.NewSpki!, FirstSeen = DateTimeOffset.UtcNow };
        lock (Gate)
        {
            foreach (var o in OriginsToUpdate(origin, s.ServerId).ToList())
                _m.Pins[o] = pin;
            _m.Pins[origin] = pin;
        }
        Save();
        foreach (var o in States.Keys.Where(k => k == origin || SameServer(k, origin)).ToList())
            States[o] = new OriginState("signed", s.NewServerId, DateTimeOffset.UtcNow);
        Log?.Invoke($"matchmaker key for {origin} replaced by the user (now {s.NewServerId})");
        return true;
    }
    /// <summary>Forget this key on every address it was remembered for (HTTPS and HTTP of the same server, and any other address with the same key).</summary>
    public static bool Unpin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        List<string> removed;
        lock (Gate)
        {
            _m.Pins.TryGetValue(origin, out var pin);
            if (pin is null)
                pin = _m.Pins.FirstOrDefault(p => SameServer(p.Key, origin)).Value;
            var id = pin?.ServerId;
            removed = _m.Pins.Keys.Where(k => k == origin || SameServer(k, origin) || (id is { Length: > 0 } && _m.Pins[k].ServerId == id)).ToList();
            foreach (var o in removed) _m.Pins.Remove(o);
        }
        Save();
        foreach (var o in removed) States.TryRemove(o, out _);
        return removed.Count > 0;
    }

    // Usual matchmaker HTTP 28090 pairs with HTTPS 28443; 80 pairs with 443. Same pairing as ServerBook.Key.
    const int UsualHttpPort = 28090, UsualHttpsPort = 28443;

    /// <summary>Host and the HTTP port of the usual HTTP/HTTPS pair, so both addresses of one matchmaker share an identity.</summary>
    public static string TwinKey(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return (origin ?? "").ToLowerInvariant();
        var port = u.IsDefaultPort ? (u.Scheme == Uri.UriSchemeHttps ? 443 : 80) : u.Port;
        if (u.Scheme == Uri.UriSchemeHttps)
            port = port == UsualHttpsPort ? UsualHttpPort : port == 443 ? 80 : port;
        return $"{u.IdnHost}:{port}".ToLowerInvariant();
    }

    /// <summary>True when two origins are the HTTP and HTTPS addresses of the same matchmaker (usual port pair, or the same host on opposite schemes).</summary>
    public static bool SameServer(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        var ka = TwinKey(a); var kb = TwinKey(b);
        if (ka.Length > 0 && ka == kb) return true;
        if (!Uri.TryCreate(a, UriKind.Absolute, out var ua) || !Uri.TryCreate(b, UriKind.Absolute, out var ub)) return false;
        if (ua.Scheme is not ("http" or "https") || ub.Scheme is not ("http" or "https")) return false;
        if (string.Equals(ua.Scheme, ub.Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(ua.IdnHost, ub.IdnHost, StringComparison.OrdinalIgnoreCase);
    }

    static IEnumerable<string> OriginsToUpdate(string origin, string? serverId)
    {
        foreach (var k in _m.Pins.Keys)
            if (k == origin || SameServer(k, origin) || (serverId is { Length: > 0 } && _m.Pins[k].ServerId == serverId))
                yield return k;
    }

    static Pin? FindPinLocked(string origin)
    {
        if (_m.Pins.TryGetValue(origin, out var pin)) return pin;
        foreach (var p in _m.Pins)
            if (SameServer(p.Key, origin)) return p.Value;
        return null;
    }

    /// <summary>One row per matchmaker for Settings → Security: HTTPS when we have it, HTTP only when that is all we have. Twins with the same key are not listed twice.</summary>
    public sealed record ServerRow(string Origin, string? HttpOrigin, string? ServerId, bool Pinned, string State, string? NewServerId, DateTimeOffset? At);

    public static IReadOnlyList<ServerRow> GroupedServers()
    {
        var raw = Pins.Select(p => (Origin: p.Key, Pin: (Pin?)p.Value))
            .Concat(Seen.Keys.Where(k => !Pins.ContainsKey(k)).Select(k => (Origin: k, Pin: (Pin?)null)))
            .Select(x =>
            {
                Seen.TryGetValue(x.Origin, out var st);
                return new { x.Origin, ServerId = x.Pin?.ServerId ?? st?.ServerId, Pinned = x.Pin is not null, State = st?.State ?? (x.Pin is null ? "unknown" : "signed"), NewServerId = st?.NewServerId, At = st?.At };
            })
            .ToList();
        var groups = new List<List<int>>();
        var taken = new bool[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            if (taken[i]) continue;
            var g = new List<int> { i }; taken[i] = true;
            var changed = true;
            while (changed)
            {
                changed = false;
                for (var j = 0; j < raw.Count; j++)
                {
                    if (taken[j]) continue;
                    if (g.Any(k => SameServer(raw[k].Origin, raw[j].Origin)
                        || (raw[k].ServerId is { Length: > 0 } id && string.Equals(id, raw[j].ServerId, StringComparison.Ordinal))))
                    { g.Add(j); taken[j] = true; changed = true; }
                }
            }
            groups.Add(g);
        }
        static int Rank(string s) => s switch { "changed" => 0, "refused" => 1, "untrusted" => 2, "unsigned" => 3, "signed" => 4, _ => 5 };
        return groups.Select(g =>
        {
            var members = g.Select(i => raw[i]).OrderBy(x => x.Origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x.Origin, StringComparer.OrdinalIgnoreCase).ToList();
            var primary = members[0];
            var http = members.Select(m => m.Origin).FirstOrDefault(o => o.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !o.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            var worst = members.OrderBy(m => Rank(m.State)).First();
            return new ServerRow(
                primary.Origin,
                primary.Origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? http : null,
                members.Select(m => m.ServerId).FirstOrDefault(id => !string.IsNullOrEmpty(id)),
                members.Any(m => m.Pinned),
                worst.State,
                worst.NewServerId,
                members.MaxBy(m => m.At ?? DateTimeOffset.MinValue)!.At);
        }).ToList();
    }

    // ---- crypto helpers (same formats as the matchmaker's federation identity) ----
    public static string Url(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[]? B64Url(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 8192) return null;
        var t = s.Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }
    private const string B32 = "abcdefghijklmnopqrstuvwxyz234567";
    public static string IdOf(byte[] spki)
    {
        var sb = new StringBuilder(); int buffer = 0, bits = 0;
        foreach (var b in SHA256.HashData(spki)) { buffer = (buffer << 8) | b; bits += 8; while (bits >= 5) { sb.Append(B32[(buffer >> (bits - 5)) & 31]); bits -= 5; } }
        if (bits > 0) sb.Append(B32[(buffer << (5 - bits)) & 31]);
        return "srv1-" + sb.ToString()[..20];
    }
    private static bool IsP256(byte[] spki)
    {
        try { using var ec = ECDsa.Create(); ec.ImportSubjectPublicKeyInfo(spki, out _); return ec.KeySize == 256; } catch (CryptographicException) { return false; }
    }
    public static bool Verify(byte[] spki, byte[] data, string? sig)
    {
        var s = B64Url(sig);
        if (s is null || s.Length != 64) return false;
        try
        {
            using var ec = ECDsa.Create(); ec.ImportSubjectPublicKeyInfo(spki, out _);
            return ec.KeySize == 256 && ec.VerifyData(data, s, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }
    public static string SignedString(string method, string target, int status, long ts, string nonce, byte[] reqBody, byte[] respBody) =>
        "exvs2-mm-resp-v1\n" + method.ToUpperInvariant() + "\n" + target + "\n" + status + "\n" + ts + "\n" + nonce + "\n" +
        Convert.ToHexString(SHA256.HashData(reqBody)).ToLowerInvariant() + "\n" + Convert.ToHexString(SHA256.HashData(respBody)).ToLowerInvariant();

    /// <summary>Canonical JSON for the identity descriptor (keys sorted, no spaces) without "sig", as the server signs it.</summary>
    public static byte[] Canonical(JsonObject o)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteCanonical(w, o, "sig");
        return ms.ToArray();
    }
    private static void WriteCanonical(Utf8JsonWriter w, JsonNode? n, string? omit)
    {
        switch (n)
        {
            case null: w.WriteNullValue(); break;
            case JsonObject o:
                w.WriteStartObject();
                foreach (var kv in o.Where(kv => kv.Key != omit).OrderBy(kv => kv.Key, StringComparer.Ordinal)) { w.WritePropertyName(kv.Key); WriteCanonical(w, kv.Value, null); }
                w.WriteEndObject(); break;
            case JsonArray a:
                w.WriteStartArray(); foreach (var x in a) WriteCanonical(w, x, null); w.WriteEndArray(); break;
            default: n.WriteTo(w); break;
        }
    }

    private static (Verdict V, string Why) ReadOnlyDecide(string origin, bool signedOk, byte[]? key, int status)
    {
        var mode = Mode;
        Pin? pin; List<TrustedMatchmaker> trusted;
        lock (Gate) { pin = FindPinLocked(origin); trusted = _m.Trusted.ToList(); }
        if (!signedOk)
        {
            // A proxy in front of the server (502/503/504) can't sign; nothing in those replies is used.
            if (status is 502 or 503 or 504 && key is null) return (Verdict.Accept, "proxy error");
            return key is not null || pin is not null || mode is MmSigMode.Require or MmSigMode.TrustList
                ? (Verdict.Refuse, "public reply signature required or invalid") : (Verdict.Accept, "not signed");
        }
        var spki = Url(key!);
        if (mode == MmSigMode.TrustList && !trusted.Any(t => t.ServerId == IdOf(key!) && t.Spki == spki))
            return (Verdict.Refuse, "key not on the trust list");
        return pin is not null && pin.Spki != spki ? (Verdict.Refuse, "key changed") : (Verdict.Accept, "signed public read");
    }

    // ---- decisions ----
    internal enum Verdict { Accept, Refuse }

    /// <summary>Decide on one reply. <paramref name="rotation"/> fetches and checks /match/identity for a key change.</summary>
    internal static async Task<(Verdict V, string Why)> DecideAsync(string origin, bool signedOk, byte[]? key, int status, Func<byte[], Task<bool>> rotation)
        => await DecideAsync(origin, signedOk, key, status, rotation, rememberIdentity: true);

    /// <summary>With <paramref name="rememberIdentity"/> false (a public discovered read) existing pins and the trust list are
    /// still enforced, but no pin is saved, no key change is accepted and nothing is recorded as seen.</summary>
    internal static async Task<(Verdict V, string Why)> DecideAsync(string origin, bool signedOk, byte[]? key, int status, Func<byte[], Task<bool>> rotation, bool rememberIdentity)
    {
        if (!rememberIdentity) return ReadOnlyDecide(origin, signedOk, key, status);
        var mode = Mode;
        Pin? pin; List<TrustedMatchmaker> trusted;
        lock (Gate) { pin = FindPinLocked(origin); trusted = _m.Trusted.ToList(); }
        var id = key is null ? null : IdOf(key);
        if (!signedOk)
        {
            // A proxy in front of the server (502/503/504) can't sign; nothing in those replies is used.
            if (status is 502 or 503 or 504 && key is null) return (Verdict.Accept, "proxy error");
            if (key is not null) { States[origin] = new("refused", id, DateTimeOffset.UtcNow); return (Verdict.Refuse, "bad signature"); }
            if (mode is MmSigMode.Require or MmSigMode.TrustList) { States[origin] = new("refused", null, DateTimeOffset.UtcNow); return (Verdict.Refuse, "not signed"); }
            if (pin is not null) { States[origin] = new("refused", pin.ServerId, DateTimeOffset.UtcNow); return (Verdict.Refuse, "this server signed before, this reply isn't signed"); }
            States[origin] = new("unsigned", null, DateTimeOffset.UtcNow);
            return (Verdict.Accept, "not signed");
        }
        var spki = Url(key!);
        if (mode == MmSigMode.TrustList && !trusted.Any(t => t.ServerId == id && t.Spki == spki))
        { States[origin] = new("untrusted", id, DateTimeOffset.UtcNow); return (Verdict.Refuse, "key not on the trust list"); }
        if (pin is null)
        {
            lock (Gate) _m.Pins.TryAdd(origin, new Pin { ServerId = id!, Spki = spki, FirstSeen = DateTimeOffset.UtcNow });
            Save();
            Log?.Invoke($"matchmaker {origin} signs its replies; key pinned ({id})");
        }
        else if (pin.Spki != spki)
        {
            if (await rotation(B64Url(pin.Spki)!))
            {
                lock (Gate)
                {
                    var next = new Pin { ServerId = id!, Spki = spki, FirstSeen = DateTimeOffset.UtcNow };
                    foreach (var o in OriginsToUpdate(origin, pin.ServerId).ToList())
                        _m.Pins[o] = next;
                    _m.Pins[origin] = next;
                }
                Save();
                Log?.Invoke($"matchmaker {origin} rotated its key ({pin.ServerId} → {id}); the old key signed the change");
            }
            else
            {
                States[origin] = new("changed", pin.ServerId, DateTimeOffset.UtcNow, id, spki);
                Log?.Invoke($"matchmaker {origin}: its key changed ({pin.ServerId} → {id}) without proof from the old key; replies refused until you accept the new key in Settings → Security");
                return (Verdict.Refuse, "key changed");
            }
        }
        else
        {
            // Same key as a remembered HTTPS/HTTP twin (or this address): remember this address too, without rewriting the file on every reply.
            bool added;
            lock (Gate) added = _m.Pins.TryAdd(origin, pin);
            if (added) Save();
        }
        States[origin] = new("signed", id, DateTimeOffset.UtcNow);
        return (Verdict.Accept, "signed");
    }
}

/// <summary>
/// [2026-11-27 plan §6] Adds X-MM-Nonce to every matchmaker request and checks X-MM-Sig on the reply (see <see cref="MmTrust"/>).
/// A refused reply surfaces as an <see cref="HttpRequestException"/>, the same as a network failure.
/// </summary>
public sealed class MmSignatureHandler : DelegatingHandler
{
    public const string NonceHeader = "X-MM-Nonce", SigHeader = "X-MM-Sig", KeyHeader = "X-MM-Key";
    public static readonly HttpRequestOptionsKey<bool> SignedOkKey = new("exvs2-mm-signed");
    private readonly long _maxReply;
    private readonly bool _rememberIdentity;

    public MmSignatureHandler(HttpMessageHandler inner, long maxReply = MmHttp.MaxReplyBytes) : this(inner, maxReply, true) { }

    /// <summary><paramref name="rememberIdentity"/> false: never enroll or rotate identities (see <see cref="MmHttp.PublicRead"/>).</summary>
    public MmSignatureHandler(HttpMessageHandler inner, long maxReply, bool rememberIdentity) : base(inner)
    { _maxReply = maxReply; _rememberIdentity = rememberIdentity; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (MmTrust.Mode == MmSigMode.Off || request.RequestUri is not { IsAbsoluteUri: true } uri) return await base.SendAsync(request, ct);
        var nonce = MmTrust.Url(RandomNumberGenerator.GetBytes(16));
        request.Headers.Remove(NonceHeader);
        request.Headers.TryAddWithoutValidation(NonceHeader, nonce);
        byte[] reqBody = Array.Empty<byte>();
        if (request.Content is not null)
        {
            await request.Content.LoadIntoBufferAsync();
            reqBody = await request.Content.ReadAsByteArrayAsync(ct);
        }
        var res = await base.SendAsync(request, ct);
        byte[] body;
        try { body = await ReadCapped(res, _maxReply, ct); }
        catch { res.Dispose(); throw; }
        var origin = MmTrust.Origin(uri);
        var (ok, key) = Check(res, request.Method.Method, uri.PathAndQuery, nonce, reqBody, body);
        var remember = _rememberIdentity && !PublicReadHttp.IsMarked(request);
        var (v, why) = await MmTrust.DecideAsync(origin, ok, key, (int)res.StatusCode, oldKey => RotationOk(uri, oldKey, key!, ct), remember);
        if (v == MmTrust.Verdict.Refuse)
        {
            res.Dispose();
            throw new HttpRequestException($"Matchmaker reply refused ({why}). See Settings → Security.", null, HttpStatusCode.BadGateway);
        }
        request.Options.Set(SignedOkKey, ok);
        var content = new ByteArrayContent(body);
        foreach (var h in res.Content.Headers) content.Headers.TryAddWithoutValidation(h.Key, h.Value);
        content.Headers.ContentLength = body.Length;
        res.Content = content;
        return res;
    }

    /// <summary>Read the reply body, never more than <paramref name="max"/> bytes (the cap comes before any signature check).</summary>
    internal static async Task<byte[]> ReadCapped(HttpResponseMessage res, long max, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength is long len && len > max) throw new HttpRequestException("Matchmaker reply is too large.");
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new HttpRequestException("Matchmaker reply is too large.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>(signature valid, key from X-MM-Key). Key is null when the reply carries no signature at all.</summary>
    internal static (bool Ok, byte[]? Key) Check(HttpResponseMessage res, string method, string target, string nonce, byte[] reqBody, byte[] body)
    {
        var sig = res.Headers.TryGetValues(SigHeader, out var sv) ? sv.FirstOrDefault() : null;
        var keyText = res.Headers.TryGetValues(KeyHeader, out var kv) ? kv.FirstOrDefault() : null;
        if (sig is null && keyText is null) return (false, null);
        var key = MmTrust.B64Url(keyText);
        if (key is null || sig is null) return (false, key ?? Array.Empty<byte>());
        var p = sig.Split('.');
        if (p.Length != 4 || p[0] != "v1" || p[1] != MmTrust.IdOf(key) || !long.TryParse(p[2], out var ts)) return (false, key);
        var s = MmTrust.SignedString(method, target, (int)res.StatusCode, ts, nonce, reqBody, body);
        return (MmTrust.Verify(key, Encoding.UTF8.GetBytes(s), p[3]), key);
    }

    /// <summary>GET /match/identity: the new key's descriptor must be self-signed and carry prev = the pinned key, signed by it.</summary>
    private async Task<bool> RotationOk(Uri uri, byte[] oldKey, byte[] newKey, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, "/match/identity"));
            using var res = await base.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return false;
            var d = JsonNode.Parse(await ReadCapped(res, 16 * 1024, ct)) as JsonObject;
            return d is not null && RotationProofOk(d, oldKey, newKey);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException) { return false; }
    }

    internal static bool RotationProofOk(JsonObject d, byte[] oldKey, byte[] newKey)
    {
        var spki = MmTrust.B64Url((string?)d["spki"]);
        var prev = MmTrust.B64Url((string?)d["prev"]);
        if (spki is null || prev is null || !spki.SequenceEqual(newKey) || !prev.SequenceEqual(oldKey)) return false;
        if (!MmTrust.Verify(spki, MmTrust.Canonical(d), (string?)d["sig"])) return false;
        return MmTrust.Verify(prev, Encoding.UTF8.GetBytes("exvs2-mm-rotate-v1\n" + (string)d["spki"]!), (string?)d["prevSig"]);
    }
}
