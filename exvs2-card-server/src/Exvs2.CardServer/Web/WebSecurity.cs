using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>Operator and owner cookies are separate. An operator cookie never grants card-owner rights.</summary>
public sealed class WebSecurity(string dataDir)
{
    public const string OpCookie = "exvs2-op", OwnerCookie = "exvs2-owner";
    private sealed record Password(string Salt, string Hash);
    private sealed record OwnerLogin(long CardId, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _opSessions = new();
    private readonly ConcurrentDictionary<string, OwnerLogin> _owners = new();
    private readonly ConcurrentDictionary<string, (int N, DateTimeOffset Since)> _failures = new();
    private string PasswordFile => Path.Combine(dataDir, "operator-password.json");
    public bool PasswordSet => File.Exists(PasswordFile);
    /// <summary>[2026-11-27 plan §9.3] Optional per-card PINs.</summary>
    public CardPins Pins { get; } = new(dataDir);
    /// <summary>A browser on this PC. The Host header must be a loopback name or an IP literal, so a DNS-rebinding page can't pose as local.</summary>
    public static bool Loopback(HttpContext h) => h.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
        && (h.Request.Host.Host is "localhost" || IPAddress.TryParse(h.Request.Host.Host.Trim('[', ']'), out _));
    public const string CsrfCookie = "exvs2-csrf", CsrfHeader = "X-CSRF-Token";

    /// <summary>[2026-11-27 plan §9.2] Host header check against DNS rebinding for requests from other devices: an IP
    /// literal, localhost, this PC's name, or a LAN-only name (.local, .lan, .home.arpa, .internal). A public domain that
    /// a hostile page re-pointed at this PC never matches.</summary>
    public static bool HostOk(HttpContext h)
    {
        var host = h.Request.Host.Host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0) return false;
        if (host == "localhost" || IPAddress.TryParse(host, out _)) return true;
        var me = Environment.MachineName.ToLowerInvariant();
        if (host == me) return true;
        foreach (var suffix in new[] { ".local", ".lan", ".home.arpa", ".internal" })
            if (host.EndsWith(suffix, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>[2026-11-27 plan §9.2] Double-submit CSRF token: a random per-browser cookie (SameSite=Strict) that the
    /// page echoes in <see cref="CsrfHeader"/>. Required for writes from other devices (LAN mode); this PC is already
    /// covered by the loopback Host check and the custom header.</summary>
    public static void EnsureCsrfCookie(HttpContext h)
    {
        if (h.Request.Cookies.ContainsKey(CsrfCookie)) return;
        h.Response.Cookies.Append(CsrfCookie, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            new CookieOptions { HttpOnly = false, SameSite = SameSiteMode.Strict, Secure = h.Request.IsHttps, Path = "/", MaxAge = TimeSpan.FromDays(30) });
    }

    public static bool CsrfOk(HttpContext h)
    {
        if (Loopback(h)) return true;
        var cookie = h.Request.Cookies.TryGetValue(CsrfCookie, out var c) ? c : null;
        var header = h.Request.Headers[CsrfHeader].ToString();
        return cookie is { Length: >= 16 } && header.Length == cookie.Length
            && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(cookie), System.Text.Encoding.ASCII.GetBytes(header));
    }

    public static bool SameOrigin(HttpContext h)
    {
        if (h.Request.Headers["X-Requested-With"] != "exvs2") return false;
        if (!CsrfOk(h)) return false;
        if (h.Request.Headers.Origin is { Count: > 0 } o)
            return o.Count == 1 && Uri.TryCreate(o[0], UriKind.Absolute, out var u) && u.Authority.Equals(h.Request.Host.Value, StringComparison.OrdinalIgnoreCase) && u.Scheme == h.Request.Scheme;
        return true;
    }
    public bool Operator(HttpContext h) => Loopback(h) || h.Request.Cookies.TryGetValue(OpCookie, out var c) && _opSessions.TryGetValue(c, out var exp) && exp > DateTimeOffset.UtcNow;
    public OwnerSession? OwnerSession(HttpContext h)
    {
        var id = Owner(h);
        return id is long cid ? new OwnerSession { Id = "web", CardId = cid, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) } : null;
    }
    public long? Owner(HttpContext h)
    {
        if (h.Request.Cookies.TryGetValue(OwnerCookie, out var c) && _owners.TryGetValue(c, out var o) && o.Expires > DateTimeOffset.UtcNow) return o.CardId;
        return null;
    }
    private static CookieOptions Cookie(HttpContext h, TimeSpan age) => new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = h.Request.IsHttps, MaxAge = age, Path = "/" };
    private string Source(HttpContext h, string kind) => kind + ":" + AddressKey(h.Connection.RemoteIpAddress);

    /// <summary>[2026-11-24 security audit L9] Backoff key for an address: IPv4 as is, IPv6 by its /64 (one home network
    /// rotates addresses inside it).</summary>
    internal static string AddressKey(IPAddress? ip)
    {
        if (ip is null) return "?";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(ip)) return ip.ToString();
        var b = ip.GetAddressBytes();
        return Convert.ToHexString(b, 0, 8).ToLowerInvariant() + "::/64";
    }

    /// <summary>[2026-11-24 security audit L9] Above this many addresses, forgotten entries are dropped.</summary>
    internal const int PruneAbove = 1024;
    internal int BackoffEntries => _failures.Count + _cardTries.Count;
    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        if (_failures.Count > PruneAbove)
            foreach (var kv in _failures) if (now - kv.Value.Since > TimeSpan.FromMinutes(1)) _failures.TryRemove(kv.Key, out _);
        var clock = Clock();
        if (_cardTries.Count > PruneAbove)
            foreach (var kv in _cardTries) if (clock - kv.Value.Last > ForgetAfter && kv.Value.Until <= clock) _cardTries.TryRemove(kv.Key, out _);
    }
    private bool Limited(HttpContext h, string kind, int max)
    {
        var key = Source(h, kind);
        return _failures.TryGetValue(key, out var f) && DateTimeOffset.UtcNow - f.Since < TimeSpan.FromMinutes(1) && f.N >= max;
    }
    private void Failed(HttpContext h, string kind) => PruneThen(() => _failures.AddOrUpdate(Source(h, kind), (1, DateTimeOffset.UtcNow), (_, old) => DateTimeOffset.UtcNow - old.Since > TimeSpan.FromMinutes(1) ? (1, DateTimeOffset.UtcNow) : (old.N + 1, old.Since)));
    private void PruneThen(Action a) { Prune(); a(); }
    public bool CheckPassword(string? plain)
    {
        if (!PasswordSet || plain is null) return false;
        try
        {
            var p = JsonSerializer.Deserialize<Password>(File.ReadAllText(PasswordFile))!;
            var hash = Rfc2898DeriveBytes.Pbkdf2(plain, Convert.FromBase64String(p.Salt), 210_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(p.Hash));
        }
        catch { return false; }
    }
    public void ChangePassword(HttpContext h, string? current, string? next)
    {
        if (!Loopback(h) && !CheckPassword(current)) throw new ApiException(403, "wrong_password", "Current operator password is wrong.");
        if (next is null || next.Length is < 8 or > 256) throw new ApiException(400, "password", "Use 8-256 characters for the operator password.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(next, salt, 210_000, HashAlgorithmName.SHA256, 32);
        AtomicSettings.Write(PasswordFile, JsonSerializer.Serialize(new Password(Convert.ToBase64String(salt), Convert.ToBase64String(hash))));
        _opSessions.Clear();
    }
    public void LoginOperator(HttpContext h, string? password)
    {
        if (Limited(h, "op", 5)) throw new ApiException(429, "rate_limit", "Too many attempts. Wait a minute.");
        if (!CheckPassword(password)) { Failed(h, "op"); throw new ApiException(401, "password", "Operator sign-in failed."); }
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _opSessions[id] = DateTimeOffset.UtcNow.AddHours(12);
        h.Response.Cookies.Append(OpCookie, id, Cookie(h, TimeSpan.FromHours(12)));
    }
    /// <summary>Prove a card's key, never via the operator session. Values used only here, never stored or logged.</summary>
    /// <param name="sayUnregistered">Only for the loopback card.ini sign-in: there it's fine to say the card simply isn't in this
    /// Client's database (the values came from this PC's own file). Typed sign-in keeps the generic message so it can't probe cards.</param>
    // ---- [2026-11-19] card sign-in by access code (like the previous card server), with per-address backoff ----
    public const int FreeTries = 5;
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5), ForgetAfter = TimeSpan.FromMinutes(15);
    private sealed record Tries(int Fails, DateTimeOffset Last, DateTimeOffset Until);
    private readonly ConcurrentDictionary<string, Tries> _cardTries = new();
    /// <summary>For tests: the clock used by the sign-in backoff.</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    private void CardBackoff(HttpContext h)
    {
        var key = Source(h, "card");
        if (_cardTries.TryGetValue(key, out var t) && t.Until > Clock())
        {
            var s = Math.Max(1, (int)Math.Ceiling((t.Until - Clock()).TotalSeconds));
            h.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new ApiException(429, "rate_limit", $"Too many wrong tries. Wait {s} s and try again.");
        }
    }

    /// <summary>5 free tries; then each wrong one waits 2, 4, 8 … s (at most 5 minutes). Forgotten after 15 quiet minutes.</summary>
    private void CardFailed(HttpContext h)
    {
        Prune();
        var now = Clock();
        _cardTries.AddOrUpdate(Source(h, "card"), _ => new Tries(1, now, now), (_, o) =>
        {
            var fails = now - o.Last > ForgetAfter ? 1 : o.Fails + 1;
            var wait = fails <= FreeTries ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(MaxWait.TotalSeconds, Math.Pow(2, fails - FreeTries)));
            return new Tries(fails, now, now + wait);
        });
    }

    private const string CardFailMessage = "Card sign-in failed. Check the access code (20 digits on your card, or accessCode in card.ini) and your PIN if you set one.";

    /// <summary>
    /// Sign in with the card's access code only. Never via the operator session. The code is used only here (as a keyed
    /// hash lookup) and is never stored or logged. Wrong codes get one generic message (no hint whether a card exists)
    /// and back off per address. Two cards sharing a code are refused, since it can't be told which one is yours.
    /// </summary>
    public void LoginOwnerByAccessCode(HttpContext h, string access, Func<string, IReadOnlyList<long>> byAccess, string? pin = null)
    {
        CardBackoff(h);
        var ids = byAccess(access);
        if (ids.Count == 0) { CardFailed(h); throw new ApiException(401, "card", CardFailMessage); }
        // [2026-11-27 plan §9.3] a card with a PIN needs it too; a missing or wrong PIN gets the same answer and backoff as a wrong code
        if (ids.Count == 1 && !Pins.Check(ids[0], pin)) { CardFailed(h); throw new ApiException(401, "card", CardFailMessage); }
        if (ids.Count > 1)
            throw new ApiException(409, "shared_code", "Two cards on this Client have this access code, so it can't tell which one is yours. Use \"Use the card in …\" on the PC with your game folder, or ask the operator.");
        _cardTries.TryRemove(Source(h, "card"), out _);
        StartOwner(h, ids[0]);
    }

    // ---- [2026-12-10] "Show access code": its own per-address counter with the same backoff curve as card sign-in ----
    private readonly ConcurrentDictionary<string, Tries> _revealTries = new();

    /// <summary>Refuse while this address is backing off after too many "Show access code" requests.</summary>
    public void RevealBackoff(HttpContext h)
    {
        if (_revealTries.TryGetValue(Source(h, "reveal"), out var t) && t.Until > Clock())
        {
            var s = Math.Max(1, (int)Math.Ceiling((t.Until - Clock()).TotalSeconds));
            h.Response.Headers.RetryAfter = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new ApiException(429, "rate_limit", $"Too many requests to show access codes. Wait {s} s and try again.");
        }
    }

    /// <summary>Count one "Show access code" request: 5 free in a row, then each one waits 2, 4, 8 … s (at most 5 minutes).
    /// The count starts over after 15 quiet minutes. Kept apart from sign-in, so showing codes never locks sign-in.</summary>
    public void RevealCounted(HttpContext h)
    {
        var key = Source(h, "reveal");
        var now = Clock();
        if (_revealTries.Count > PruneAbove)
            foreach (var kv in _revealTries) if (now - kv.Value.Last > ForgetAfter && kv.Value.Until <= now) _revealTries.TryRemove(kv.Key, out _);
        _revealTries.AddOrUpdate(key, _ => new Tries(1, now, now), (_, o) =>
        {
            var n = now - o.Last > ForgetAfter ? 1 : o.Fails + 1;
            var wait = n <= FreeTries ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(MaxWait.TotalSeconds, Math.Pow(2, n - FreeTries)));
            return new Tries(n, now, now + wait);
        });
    }

    /// <summary>Loopback "Use the card in …": both values come from this PC's own card.ini (never sent to the browser).</summary>
    /// <param name="sayUnregistered">Only here may it say the card simply isn't in this Client's database.</param>
    public long LoginOwner(HttpContext h, string access, string chip, Func<string, (long Id, byte[] Key)?> lookup, bool sayUnregistered = false)
    {
        CardBackoff(h);
        var k = CardKeys.Derive(access, chip);
        var card = lookup(k.Uid);
        if (card is null && sayUnregistered)
            throw new ApiException(404, "card_not_here", "This card isn't on this Client yet. Import your old card server (Settings) or insert the card on a cab once.");
        if (card is null || !CryptographicOperations.FixedTimeEquals(card.Value.Key, k.Key))
        { CardFailed(h); throw new ApiException(401, "card", CardFailMessage); }
        _cardTries.TryRemove(Source(h, "card"), out _);
        StartOwner(h, card.Value.Id);
        return card.Value.Id;
    }

    private void StartOwner(HttpContext h, long cardId)
    {
        foreach (var old in _owners.Where(kv => kv.Value.CardId == cardId).Select(kv => kv.Key).ToList())
            _owners.TryRemove(old, out _);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _owners[id] = new OwnerLogin(cardId, DateTimeOffset.UtcNow.AddMinutes(30));
        h.Response.Cookies.Append(OwnerCookie, id, Cookie(h, TimeSpan.FromMinutes(30)));
    }
    public void Logout(HttpContext h)
    {
        if (h.Request.Cookies.TryGetValue(OpCookie, out var o)) _opSessions.TryRemove(o, out _);
        if (h.Request.Cookies.TryGetValue(OwnerCookie, out var c)) _owners.TryRemove(c, out _);
        h.Response.Cookies.Delete(OpCookie); h.Response.Cookies.Delete(OwnerCookie);
    }
    /// <summary>End only the card-owner web session. The operator cookie, if any, is left alone.</summary>
    public void LogoutOwner(HttpContext h)
    {
        if (h.Request.Cookies.TryGetValue(OwnerCookie, out var c)) _owners.TryRemove(c, out _);
        h.Response.Cookies.Delete(OwnerCookie);
    }
}
