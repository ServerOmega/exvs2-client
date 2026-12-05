using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] Hands a cab its Client card through the hook instead of the game folder's card.ini. When the Client starts
/// a cab, it puts <see cref="EnvVar"/> = "127.0.0.1:&lt;port&gt;/&lt;token&gt;" in that cab's environment. The hook
/// (ClientCard=1) asks this Client for the card once over loopback with that token, then gives the game the card as a
/// touch, so card.ini is never read. A cab started any other way has no token, and the hook leaves the folder's own card
/// reader alone (card.ini as before). Tokens are 128-bit, one per launch, bound to one cab, used once, and expire.
/// Nothing here logs a token or a card.
/// </summary>
public sealed class CardHandoff
{
    public const string EnvVar = "EXVS2_CARD_HANDOFF";
    public const string RoutePath = "/hook/card";
    public static readonly TimeSpan DefaultLife = TimeSpan.FromMinutes(10);
    /// <summary>[2026-12-05] Life of the follow-up token a running cab's hook gets with each card (live card changes).</summary>
    public static readonly TimeSpan NextLife = TimeSpan.FromHours(24);

    sealed record Ticket(string FolderId, DateTimeOffset Expires);

    private readonly Dictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _life;

    public CardHandoff(Func<DateTimeOffset>? now = null, TimeSpan? life = null)
    { _now = now ?? (() => DateTimeOffset.UtcNow); _life = life ?? DefaultLife; }

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    /// <summary>A new one-time token for this cab, as the environment value the hook reads.</summary>
    public string Issue(string folderId, int port)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            Sweep();
            RevokeFolderLocked(folderId);   // a new start of this cab: tokens from its last run stop working
            _tickets[Hash(token)] = new(folderId, _now() + _life);
        }
        return $"127.0.0.1:{port}/{token}";
    }

    /// <summary>
    /// [2026-12-05] Live card changes: with each card it hands over, the Client gives the running cab's hook one new
    /// one-time token for its next card read, bound to the same cab. Still one use per token, loopback only.
    /// </summary>
    public string IssueNext(string folderId)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            Sweep();
            _tickets[Hash(token)] = new(folderId, _now() + NextLife);
        }
        return token;
    }

    /// <summary>Drop every token for this cab.</summary>
    public void RevokeFolder(string folderId) { lock (_gate) RevokeFolderLocked(folderId); }

    void RevokeFolderLocked(string folderId)
    {
        foreach (var k in _tickets.Where(kv => kv.Value.FolderId == folderId).Select(kv => kv.Key).ToList()) _tickets.Remove(k);
    }

    /// <summary>The token from an env value made by <see cref="Issue"/>.</summary>
    public static string? TokenOf(string envValue)
    {
        var i = envValue.LastIndexOf('/');
        return i < 0 ? null : envValue[(i + 1)..];
    }

    /// <summary>Use a token once. Returns the cab's folder id, or null (unknown, used or expired).</summary>
    public string? Redeem(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 32 || !token.All(Uri.IsHexDigit)) return null;
        var h = Hash(token.ToLowerInvariant());
        lock (_gate)
        {
            Sweep();
            if (!_tickets.Remove(h, out var t)) return null;
            return t.Expires >= _now() ? t.FolderId : null;
        }
    }

    /// <summary>Drop a token that will never be used (the cab didn't start).</summary>
    public void Revoke(string envValue)
    {
        if (TokenOf(envValue) is not { } t) return;
        lock (_gate) _tickets.Remove(Hash(t.ToLowerInvariant()));
    }

    public int Pending { get { lock (_gate) { Sweep(); return _tickets.Count; } } }

    void Sweep()
    {
        var now = _now();
        foreach (var k in _tickets.Where(kv => kv.Value.Expires < now).Select(kv => kv.Key).ToList()) _tickets.Remove(k);
    }

    /// <summary>
    /// True when a cab's card server setting points at this Client (this PC, on this Client's port when a port is given).
    /// Only then does the hook get the Client card; a cab aimed at any other card server keeps using its card.ini.
    /// </summary>
    /// <summary>Whether a cab this Client starts gets a handoff: it uses the Client card, has one, the per-cab
    /// "Use my Client card in this cab" is on, and its card server is this Client.</summary>
    public static bool Wanted(bool useClientCard, bool hasCard, bool hookCardOn, string? server, int clientPort, Func<IEnumerable<IPAddress>>? localAddresses = null) =>
        useClientCard && hasCard && hookCardOn && ServerIsThisClient(server, clientPort, localAddresses);

    public static bool ServerIsThisClient(string? server, int clientPort, Func<IEnumerable<IPAddress>>? localAddresses = null)
    {
        if (string.IsNullOrWhiteSpace(server)) return false;
        var s = server.Trim();
        if (s.Contains("://")) { if (!Uri.TryCreate(s, UriKind.Absolute, out var u)) return false; s = u.Authority; }
        s = s.TrimEnd('/');
        string host = s; int? port = null;
        var colon = s.LastIndexOf(':');
        if (colon > 0 && !s.EndsWith(']') && s.IndexOf(':') == colon)
        {
            if (!int.TryParse(s[(colon + 1)..], out var p)) return false;
            host = s[..colon]; port = p;
        }
        if (port is int pp && pp != clientPort) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        try { return (localAddresses ?? LocalAddresses)().Any(a => a.Equals(ip)); }
        catch (Exception) { return false; }
    }

    static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(u => u.Address));
}
