using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;

namespace Exvs2.CardServer.Local.Net;

public enum MatchState { NotSet, Checking, Online, Unreachable }
public sealed record MatchmakerStatus(MatchState State, string Message, int? Online, int? Searching, DateTimeOffset? CheckedAt, int? InMatch = null,
    string? Version = null, int? PingMs = null, int? SearchingClassPartner = null);

/// <summary>
/// The window's "Matchmaking" light: GET {base}/status of the configured matchmaker (base = matchUrl without
/// "/match"), the public read-only status documented in ONLINE_MATCHMAKING.md. 3 s timeout, 64 KiB max, no redirects.
/// </summary>
public sealed class MatchmakerProbe
{
    private readonly HttpClient _http;
    public MatchmakerProbe(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        // [2026-12-08, from #15] requests marked as public discovered reads connect only to a checked public IP
        _http = new HttpClient(handler ?? Core.Matchmaking.MmHttp.Signed(new Core.Matchmaking.PublicReadRouter(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }), 64 * 1024)) { Timeout = limit, MaxResponseContentBufferSize = 64 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(Core.BuildInfo.UserAgent);
    }

    public MatchmakerStatus Last { get; private set; } = new(MatchState.NotSet, MatchmakingCarryover.NoDefaultServer, null, null, null);

    /// <summary>
    /// The exception that ended the last <see cref="CheckAsync"/> (null when the server sent an HTTP reply, or no
    /// address is set). Lets callers tell a TLS or certificate failure from a refused, reset or timed-out connection.
    /// </summary>
    public Exception? LastError { get; private set; }

    public static string? StatusUrl(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl) || !Uri.TryCreate(matchUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/match", StringComparison.OrdinalIgnoreCase)) path = path[..^"/match".Length];
        return $"{u.Scheme}://{u.Authority}{path}/status";
    }

    public Task<MatchmakerStatus> CheckAsync(string? matchUrl, CancellationToken ct = default) => CheckAsync(matchUrl, publicRead: false, ct);

    /// <summary>With <paramref name="publicRead"/> this /status read of a server a master list lists is a public discovered read:
    /// it connects only to a checked public IP when the host is public, its reply's signature is verified without saving or
    /// rotating an identity, and the STUN the server advertises is not recorded.</summary>
    public async Task<MatchmakerStatus> CheckAsync(string? matchUrl, bool publicRead, CancellationToken ct = default)
    {
        var url = StatusUrl(matchUrl);
        LastError = null;
        if (url is null) return Last = new(MatchState.NotSet, MatchmakingCarryover.NoDefaultServer, null, null, DateTimeOffset.Now);
        try
        {
            var sw = Stopwatch.StartNew();
            using var req = new HttpRequestMessage(HttpMethod.Get, url).AsPublicRead(publicRead);
            using var resp = await _http.SendAsync(req, ct);
            sw.Stop();
            // Round trip from this Client to the matchmaker's public /status (DNS + connect + response).
            var pingMs = (int)Math.Clamp(Math.Round(sw.Elapsed.TotalMilliseconds), 0, 60_000);
            if (!resp.IsSuccessStatusCode) return Last = new(MatchState.Unreachable, $"Matchmaking server answered {(int)resp.StatusCode}.", null, null, DateTimeOffset.Now);
            JsonNode? j = null;
            try { j = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)); } catch (JsonException) { }
            int? Num(params string[] names) { foreach (var n in names) if (j?[n] is JsonValue v && v.TryGetValue<int>(out var i)) return i; return null; }
            // ONLINE_MATCHMAKING.md: {"version":"0.7.0+0f850d1","online":16,"searching":14,"inMatch":2,...}; older ones say "0.6.0-dev"
            // [2026-11-25 server package] the STUN a matchmaker behind NAT advertises for cabs (Core.Matchmaking.AdvertisedStun)
            if (!publicRead)
                Core.Matchmaking.AdvertisedStun.Note(matchUrl, j?["stun"] is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : null);
            var version = j?["version"] is JsonValue vv && vv.TryGetValue<string>(out var vs) ? Core.BuildInfo.CleanVersion(vs) : null;
            return Last = new(MatchState.Online, "Matchmaking server is online.", Num("online"), Num("searching"), DateTimeOffset.Now, Num("inMatch"), version, pingMs, Num("searchingClassPartner"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or System.Net.Sockets.SocketException)
        {
            LastError = ex;
            return Last = new(MatchState.Unreachable, "Matchmaking server isn't answering.", null, null, DateTimeOffset.Now);
        }
    }
}
