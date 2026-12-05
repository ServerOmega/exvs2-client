namespace Exvs2.CardServer.Http;

public sealed record ChallengeDto(string ChallengeId, string Nonce, string ServerId, long ServerTime, DateTimeOffset ExpiresAt);
public sealed record SessionDto(string SessionId, long CardId, DateTimeOffset ExpiresAt);

/// <summary>
/// A signed-in card owner. Only <see cref="OwnerAuth"/> can create one, and every change to card-owned data takes
/// one as its first argument, so the operator API (which never has one) cannot reach those changes.
/// </summary>
public sealed class OwnerSession
{
    internal OwnerSession() { }
    public required string Id { get; init; }
    public required long CardId { get; init; }
    internal byte[] Key { get; init; } = Array.Empty<byte>();
    public required DateTimeOffset ExpiresAt { get; init; }
    internal Dictionary<string, long> SeenNonces { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Owner sign-in and request verification (docs/ADMIN-API.md §2), carried over from the prototype and backed by the
/// real card store. The server id is persisted, so proofs are bound to this server install.
/// </summary>
public sealed class OwnerAuth
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ClockWindow = TimeSpan.FromSeconds(120);
    public const int MaxFailuresPerMinute = 10;

    private sealed record Challenge(string Id, string Nonce, string Lookup, DateTimeOffset ExpiresAt);

    private readonly Func<string, (long CardId, byte[] Key)?> _keyFor;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OwnerSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Count, DateTimeOffset Since)> _failures = new(StringComparer.Ordinal);

    public OwnerAuth(string serverId, Func<string, (long CardId, byte[] Key)?> keyFor, TimeProvider time)
    {
        ServerId = serverId; _keyFor = keyFor; _time = time;
    }

    public string ServerId { get; }
    private DateTimeOffset Now => _time.GetUtcNow();

    private static ApiException Fail(string code = "auth_failed", string message = "Sign-in failed. Check that this card is on this card server.") => new(401, code, message);

    public ChallengeDto CreateChallenge(string? lookup)
    {
        if (string.IsNullOrWhiteSpace(lookup) || lookup.Length > 64) throw new ApiException(400, "bad_request", "\"lookup\" is required.");
        lock (_gate)
        {
            Purge();
            if (_challenges.Count > 10_000) throw new ApiException(429, "too_many_attempts", "Too many sign-in attempts. Try again in a minute.");
            var c = new Challenge(OwnerCrypto.RandomB64(16), OwnerCrypto.RandomB64(32), lookup, Now + ChallengeLifetime);
            _challenges[c.Id] = c;
            return new ChallengeDto(c.Id, c.Nonce, ServerId, Now.ToUnixTimeSeconds(), c.ExpiresAt);
        }
    }

    public OwnerSession CreateSession(string? challengeId, string? clientNonce, string? proof, string remote)
    {
        lock (_gate)
        {
            if (_failures.TryGetValue(remote, out var f) && f.Count >= MaxFailuresPerMinute && Now - f.Since < TimeSpan.FromMinutes(1))
                throw new ApiException(429, "too_many_attempts", "Too many failed sign-ins. Try again in a minute.");
            if (string.IsNullOrEmpty(challengeId) || !_challenges.Remove(challengeId, out var ch)) { Failed(remote); throw Fail(); }
            if (ch.ExpiresAt <= Now) { Failed(remote); throw Fail("challenge_expired", "The sign-in took too long. Try again."); }
            Purge();
            if (string.IsNullOrEmpty(clientNonce) || clientNonce.Length is < 16 or > 64) { Failed(remote); throw Fail(); }
            var found = _keyFor(ch.Lookup);
            var key = found?.Key ?? new byte[32];
            var expected = OwnerCrypto.Proof(key, ServerId, ch.Id, ch.Nonce, clientNonce);
            if (found is null | !OwnerCrypto.SameB64(proof, expected)) { Failed(remote); throw Fail(); }
            _failures.Remove(remote);
            var s = new OwnerSession
            {
                Id = OwnerCrypto.RandomB64(24), CardId = found!.Value.CardId,
                Key = OwnerCrypto.SessionKey(key, ServerId, ch.Id, ch.Nonce, clientNonce), ExpiresAt = Now + SessionLifetime,
            };
            _sessions[s.Id] = s;
            return s;
        }
    }

    private void Failed(string remote)
    {
        if (_failures.TryGetValue(remote, out var f) && Now - f.Since < TimeSpan.FromMinutes(1)) _failures[remote] = (f.Count + 1, f.Since);
        else _failures[remote] = (1, Now);
    }

    public OwnerSession Verify(string? sessionId, string? tsText, string? nonce, string? sig, string method, string rawTarget, string bodyHash)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var s))
                throw Fail("session_unknown", "Not signed in, or the server restarted. Sign in again.");
            if (s.ExpiresAt <= Now) { _sessions.Remove(s.Id); throw Fail("session_expired", "The sign-in expired. Sign in again."); }
            if (!long.TryParse(tsText, out var ts) || Math.Abs(Now.ToUnixTimeSeconds() - ts) > (long)ClockWindow.TotalSeconds)
                throw Fail("stale_request", "The request is too old or the clock is off.");
            if (string.IsNullOrEmpty(nonce) || nonce.Length is < 16 or > 64) throw Fail("bad_signature", "The request signature is missing or wrong.");
            var expected = OwnerCrypto.FromB64Url(OwnerCrypto.Sign(s.Key, OwnerCrypto.RequestString(method, rawTarget, ts, nonce, bodyHash)))!;
            if (!OwnerCrypto.SameB64(sig, expected)) throw Fail("bad_signature", "The request signature is missing or wrong.");
            if (s.SeenNonces.ContainsKey(nonce)) throw Fail("replayed", "This request was already used.");
            var cutoff = Now.ToUnixTimeSeconds() - (long)ClockWindow.TotalSeconds * 2;
            foreach (var old in s.SeenNonces.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList()) s.SeenNonces.Remove(old);
            if (s.SeenNonces.Count > 50_000) throw new ApiException(429, "too_many_requests", "Too many requests in this session.");
            s.SeenNonces[nonce] = ts;
            return s;
        }
    }

    internal static byte[] KeyOf(OwnerSession s) => s.Key;

    public void Logout(string sessionId) { lock (_gate) _sessions.Remove(sessionId); }

    private void Purge()
    {
        var now = Now;
        foreach (var k in _challenges.Where(c => c.Value.ExpiresAt <= now).Select(c => c.Key).ToList()) _challenges.Remove(k);
        foreach (var k in _sessions.Where(c => c.Value.ExpiresAt <= now).Select(c => c.Key).ToList()) _sessions.Remove(k);
        foreach (var k in _failures.Where(c => now - c.Value.Since >= TimeSpan.FromMinutes(1)).Select(c => c.Key).ToList()) _failures.Remove(k);
    }
}
