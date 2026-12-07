using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// When the user adds a master list or matchmaker URL, prefer HTTPS if it answers: short timeout, a valid
/// certificate, and the same list or status endpoint the Client already uses to check a server. A URL the
/// user typed as https:// is never rewritten to http. Bare hosts and http:// URLs fall back to HTTP silently
/// when HTTPS does not answer. A one-line error is returned only when neither answers.
/// </summary>
public static class HttpsFirst
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Shown only when a bare host answers on neither HTTPS nor HTTP. No host, address or location.</summary>
    public const string BothFailed = "The server didn't answer on HTTPS or HTTP.";

    public const string BadMatch = "Use an http(s) matchmaking address, e.g. host:28090.";
    public const string BadMaster = "Use an http(s) master server address, e.g. https://master.example.net.";

    /// <summary>Default: probe HTTPS on add, and again at startup or when a saved Auto server fails.</summary>
    public const string ModeAuto = "auto";
    /// <summary>Manual override: stay on HTTPS and never fall back to HTTP.</summary>
    public const string ModeHttps = "https";
    /// <summary>Manual override: stay on HTTP and never auto-upgrade to HTTPS.</summary>
    public const string ModeHttp = "http";

    public const string FellBackHttp = "HTTPS didn't answer, so the Client is using HTTP.";
    public const string SwitchedHttps = "This server answers on HTTPS, so the Client switched to it.";
    public const string SomeSwitchedHttps = "Some saved servers now use HTTPS.";
    public const string BadMode = "Pick Auto, Always HTTPS, or Always HTTP.";
    /// <summary>Shown when a manual switch to HTTPS finds nothing answering there. No host, address or location.</summary>
    public const string HttpsDidntAnswer = "The server didn't answer on HTTPS.";

    public static bool TryParseMode(string? raw, out string mode)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant();
        if (t is ModeAuto or ModeHttps or ModeHttp) { mode = t; return true; }
        mode = ModeAuto;
        return false;
    }

    public static string NormalizeMode(string? raw) => TryParseMode(raw, out var mode) ? mode : ModeAuto;

    /// <summary>One-line note when a newly added server stayed on HTTP because HTTPS didn't answer.</summary>
    public static string? AddFallbackNote(string? typed, string? saved)
    {
        if (TypedHttps(typed)) return null;
        var url = ClientRuntime.NormalizeMatchUrl(saved ?? "") ?? saved ?? "";
        if (url.Length == 0 || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
        return MatchCandidate(url) is null ? null : FellBackHttp;
    }

    public static bool TypedHttps(string? raw) =>
        (raw ?? "").Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static bool TypedScheme(string? raw) =>
        (raw ?? "").Trim().Contains("://", StringComparison.Ordinal);

    /// <summary>
    /// The text <see cref="PreferMatchAsync"/> should see: a typed http(s):// URL as written, or a bare host
    /// with the optional port field joined the same way Setup does (so a bare host stays bare).
    /// </summary>
    public static string MatchTypedInput(string? addr, string? portText)
    {
        var combined = ClientRuntime.CombinedMatchUrl(addr, portText);
        if (string.IsNullOrEmpty(combined)) return (addr ?? "").Trim();
        if (TypedScheme(addr)) return (addr ?? "").Trim();
        return combined.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? combined["http://".Length..] : (addr ?? "").Trim();
    }


    /// <summary>A default handler that validates certificates, follows no redirects and keeps no cookies.</summary>
    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = Timeout,
    };

    /// <summary>
    /// The HTTPS address to probe for a normalized http:// match URL. The usual matchmaker port becomes the
    /// usual HTTPS port; any other http port keeps its host and path on https (port 80 becomes the default
    /// HTTPS port). Null when the URL is already https or not http(s).
    /// </summary>
    public static string? MatchCandidate(string? normalized)
    {
        if (string.IsNullOrEmpty(normalized) || !Uri.TryCreate(normalized, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp)
            return null;
        if (ClientRuntime.HttpsUpgradeUrl(normalized) is { } usual) return usual;
        var b = new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Query = "", Fragment = "" };
        if (u.IsDefaultPort || u.Port == 80) b.Port = -1;
        else if (u.Port == ClientRuntime.DefaultMatchmakerPort) b.Port = ClientRuntime.DefaultMatchmakerHttpsPort;
        if (u.AbsolutePath is "" or "/") b.Path = "/match";
        return b.Uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>https:// for a saved master http:// URL (port 80 becomes the default HTTPS port). Null if already https.</summary>
    public static string? MasterCandidate(string? normalized)
    {
        if (string.IsNullOrEmpty(normalized) || !Uri.TryCreate(normalized, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp)
            return null;
        return ClientRuntime.MasterHttpsUpgradeUrl(normalized) ?? SwitchScheme(normalized, https: true);
    }

    /// <summary>
    /// The HTTP address to try when a saved https:// match URL fails. The usual HTTPS port becomes the usual
    /// HTTP port; any other https port keeps its host and path on http. Null when the URL is already http.
    /// </summary>
    public static string? HttpCandidate(string? normalized)
    {
        if (string.IsNullOrEmpty(normalized) || !Uri.TryCreate(normalized, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            return null;
        if (u.Port == ClientRuntime.DefaultMatchmakerHttpsPort)
        {
            var usual = new UriBuilder(u) { Scheme = Uri.UriSchemeHttp, Port = ClientRuntime.DefaultMatchmakerPort, Query = "", Fragment = "" };
            if (u.AbsolutePath is "" or "/") usual.Path = "/match";
            return usual.Uri.AbsoluteUri.TrimEnd('/');
        }
        return SwitchScheme(normalized, https: false);
    }

    /// <summary>
    /// Re-check a saved match URL. Auto prefers HTTPS when it answers with a valid certificate, and falls back
    /// to HTTP with a one-line note. Manual HTTPS never falls back; manual HTTP never upgrades.
    /// </summary>
    public static async Task<(string Url, string? Note)> ReconcileMatchAsync(string? saved, string? mode, Func<string, CancellationToken, Task<bool>> probe, CancellationToken ct = default)
    {
        var url = ClientRuntime.NormalizeMatchUrl(saved ?? "") ?? (saved ?? "").Trim();
        if (url.Length == 0) return ("", null);
        mode = NormalizeMode(mode);
        var https = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : MatchCandidate(url);
        var http = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? HttpCandidate(url) : url;
        if (mode == ModeHttps)
            return (https ?? url, null);
        if (mode == ModeHttp)
            return (http ?? url, null);
        if (https is not null && await probe(https, ct).ConfigureAwait(false))
            return (https, SameUrl(https, url) ? null : SwitchedHttps);
        if (http is not null && SameUrl(http, url))
            return (url, null);
        if (http is not null && await probe(http, ct).ConfigureAwait(false))
            return (http, FellBackHttp);
        return (url, null);
    }

    internal static bool SameUrl(string a, string b) =>
        string.Equals(ClientRuntime.NormalizeMatchUrl(a) ?? a, ClientRuntime.NormalizeMatchUrl(b) ?? b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same host and path on the other scheme. Port 80 becomes the default HTTPS port, 443 the default HTTP port.</summary>
    public static string? SwitchScheme(string? url, bool https)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return null;
        var want = https ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var b = new UriBuilder(u) { Scheme = want, Query = "", Fragment = "" };
        if (https && (u.Scheme == Uri.UriSchemeHttp && (u.IsDefaultPort || u.Port == 80))) b.Port = -1;
        else if (!https && (u.Scheme == Uri.UriSchemeHttps && (u.IsDefaultPort || u.Port == 443))) b.Port = -1;
        return b.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>
    /// Pick the URL to save for a typed matchmaker address. <paramref name="probe"/> is given a full match URL
    /// (the same one <see cref="MatchmakerProbe"/> would check).
    /// </summary>
    public static async Task<string> PreferMatchAsync(string? raw, Func<string, CancellationToken, Task<bool>> probe, CancellationToken ct = default)
    {
        var typed = (raw ?? "").Trim();
        var normalized = ClientRuntime.NormalizeMatchUrl(typed) ?? throw new ApiException(400, "match_url", BadMatch);
        if (normalized.Length == 0) return "";
        if (TypedHttps(typed)) return normalized;
        var https = MatchCandidate(normalized);
        if (https is not null && await probe(https, ct).ConfigureAwait(false)) return https;
        if (TypedScheme(typed)) return normalized;
        if (await probe(normalized, ct).ConfigureAwait(false)) return normalized;
        throw new ApiException(400, "match_url", BothFailed);
    }

    /// <summary>
    /// Pick the URL to save for a typed master list address. <paramref name="probe"/> is given a normalized
    /// master base URL; it should hit the same /api/v1/servers list the Client already fetches.
    /// </summary>
    public static async Task<string> PreferMasterAsync(string? raw, Func<string, CancellationToken, Task<bool>> probe, CancellationToken ct = default)
    {
        var typed = (raw ?? "").Trim();
        if (typed.Length == 0) return "";
        var normalized = ClientMasterList.Normalize(typed) ?? throw new ApiException(400, "master_url", BadMaster);
        if (normalized.Length == 0) return "";
        if (TypedHttps(typed)) return normalized;
        if (normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (await probe(normalized, ct).ConfigureAwait(false)) return normalized;
            var http = SwitchScheme(normalized, https: false);
            if (http is not null && await probe(http, ct).ConfigureAwait(false)) return http;
            throw new ApiException(400, "master_url", BothFailed);
        }
        var https = MasterCandidate(normalized);
        if (https is not null && await probe(https, ct).ConfigureAwait(false)) return https;
        return normalized;
    }

    /// <summary>GET {base}/status, the same public health endpoint <see cref="MatchmakerProbe"/> uses. Certificates are validated.</summary>
    public static async Task<bool> ProbeMatchAsync(string matchUrl, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        // MatchmakerProbe disposes the handler it is given; wrap a caller's handler so it stays open.
        var probe = new MatchmakerProbe(handler is null ? Handler() : new LeaveOpenHandler(handler));
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            var st = await probe.CheckAsync(matchUrl, cts.Token).ConfigureAwait(false);
            // any 200 is not enough (a web server that answers every path would pass): the reply must look like a matchmaker's status
            return st.State == MatchState.Online && (st.Version is not null || st.Online is not null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>GET {base}/api/v1/servers, the same list endpoint the Client already uses. Certificates are validated.</summary>
    public static async Task<bool> ProbeMasterAsync(string masterUrl, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var url = ClientMasterList.Normalize(masterUrl);
        if (string.IsNullOrEmpty(url)) return false;
        var own = handler is null;
        var inner = handler ?? Handler();
        try
        {
            using var http = new HttpClient(inner, disposeHandler: own) { Timeout = Timeout };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            using var res = await http.GetAsync(url + "/api/v1/servers", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return false;
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > ClientMasterList.MaxBytes) return false;
            }
            var reply = JsonSerializer.Deserialize<MasterProbeReply>(ms.ToArray());
            return string.Equals(reply?.Service, "exvs2-master", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
            or JsonException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Forwards requests but does not dispose the inner handler (the caller owns it).</summary>
    private sealed class LeaveOpenHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing) { /* leave inner open */ }
    }

    private sealed class MasterProbeReply
    {
        [System.Text.Json.Serialization.JsonPropertyName("service")] public string? Service { get; set; }
    }
}
