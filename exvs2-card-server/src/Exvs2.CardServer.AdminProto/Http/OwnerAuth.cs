using System.Security.Cryptography;
using Exvs2.CardServer.AdminProto.Service;

namespace Exvs2.CardServer.AdminProto.Http;

public sealed record ChallengeDto(string ChallengeId, string Nonce, string ServerId, long ServerTime, DateTimeOffset ExpiresAt);
public sealed record SessionDto(string SessionId, int CardId, DateTimeOffset ExpiresAt);

/// <summary>
/// Owner sign-in and request verification. Challenges are single use and short lived; sessions are short lived; every
/// request is signed with a key that never crosses the network, with a timestamp window and a per-session nonce list,
/// so a captured request can't be replayed or altered.
/// </summary>
public sealed class OwnerAuth
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ClockWindow = TimeSpan.FromSeconds(120);
    public const int MaxFailuresPerMinute = 10;

    public sealed class Session
    {
        public required string Id { get; init; }
        public required int CardId { get; init; }
        public required byte[] Key { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public Dictionary<string, long> SeenNonces { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Challenge(string Id, string Nonce, string Lookup, DateTimeOffset ExpiresAt);

    private readonly AdminService _svc;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Count, DateTimeOffset Since)> _failures = new(StringComparer.Ordinal);

    public OwnerAuth(AdminService svc, TimeProvider time)
    {
        _svc = svc; _time = time;
        ServerId = OwnerCrypto.RandomB64(12);
    }

    /// <summary>Random per server install (per process in the prototype). Bound into every proof so a proof for one server is useless on another.</summary>
    public string ServerId { get; }
    private DateTimeOffset Now => _time.GetUtcNow();

    private static AdminException Fail(string code = "auth_failed", string message = "Sign-in failed. Check that this card is on this card server.") =>
        new(401, code, message);

    /// <summary>Always returns a challenge, even for a lookup no card has, so the endpoint can't be used to probe for cards.</summary>
    public ChallengeDto CreateChallenge(string? lookup)
    {
        if (string.IsNullOrWhiteSpace(lookup) || lookup.Length > 64) throw new AdminException(400, "bad_request", "\"lookup\" is required.");
        lock (_gate)
        {
            Purge();
            if (_challenges.Count > 10_000) throw new AdminException(429, "too_many_attempts", "Too many sign-in attempts. Try again in a minute.");
            var c = new Challenge(OwnerCrypto.RandomB64(16), OwnerCrypto.RandomB64(32), lookup, Now + ChallengeLifetime);
            _challenges[c.Id] = c;
            return new ChallengeDto(c.Id, c.Nonce, ServerId, Now.ToUnixTimeSeconds(), c.ExpiresAt);
        }
    }

    /// <summary>Checks the proof and opens a session. Returns the session (its key signs the response, proving the server also knows the card key).</summary>
    public Session CreateSession(string? challengeId, string? clientNonce, string? proof, string remote)
    {
        lock (_gate)
        {
            if (_failures.TryGetValue(remote, out var f) && f.Count >= MaxFailuresPerMinute && Now - f.Since < TimeSpan.FromMinutes(1))
                throw new AdminException(429, "too_many_attempts", "Too many failed sign-ins. Try again in a minute.");
            if (string.IsNullOrEmpty(challengeId) || !_challenges.Remove(challengeId, out var ch)) { Failed(remote); throw Fail(); } // single use
            if (ch.ExpiresAt <= Now) { Failed(remote); throw Fail("challenge_expired", "The sign-in took too long. Try again."); }
            Purge();
            if (string.IsNullOrEmpty(clientNonce) || clientNonce.Length is < 16 or > 64) { Failed(remote); throw Fail(); }
            var found = _svc.OwnerKeyFor(ch.Lookup);
            // Compare against a dummy key when the lookup is unknown, so both paths do the same work.
            var key = found?.Key ?? new byte[32];
            var expected = OwnerCrypto.Proof(key, ServerId, ch.Id, ch.Nonce, clientNonce);
            if (found is null | !OwnerCrypto.SameB64(proof, expected)) { Failed(remote); throw Fail(); }
            _failures.Remove(remote);
            var s = new Session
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

    /// <summary>Verifies one signed request. Order matters: the nonce is only recorded after the signature checks out.</summary>
    public Session Verify(string? sessionId, string? tsText, string? nonce, string? sig, string method, string rawTarget, string bodyHash)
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
            if (s.SeenNonces.Count > 50_000) throw new AdminException(429, "too_many_requests", "Too many requests in this session.");
            s.SeenNonces[nonce] = ts;
            return s;
        }
    }

    public void Logout(string sessionId) { lock (_gate) _sessions.Remove(sessionId); }

    private void Purge()
    {
        var now = Now;
        foreach (var k in _challenges.Where(c => c.Value.ExpiresAt <= now).Select(c => c.Key).ToList()) _challenges.Remove(k);
        foreach (var k in _sessions.Where(c => c.Value.ExpiresAt <= now).Select(c => c.Key).ToList()) _sessions.Remove(k);
        foreach (var k in _failures.Where(c => now - c.Value.Since >= TimeSpan.FromMinutes(1)).Select(c => c.Key).ToList()) _failures.Remove(k);
    }
}
