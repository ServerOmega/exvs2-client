using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// When the user adds a master list or matchmaker URL, prefer HTTPS if it answers: short timeout, a valid
/// certificate, and the same list or status endpoint the Client already uses to check a server. A URL the
/// user typed as https:// is never rewritten to http. Bare hosts and http:// URLs stay on HTTP when HTTPS
/// does not answer at add time. Once a saved Auto server has answered on HTTPS, Auto never drops to HTTP
/// by itself: the Client keeps HTTPS, retries the probe, and asks before using HTTP.
/// </summary>
public static class HttpsFirst
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    /// <summary>Second try when a saved HTTPS server stops answering, so a single slow probe is not enough to ask.</summary>
    public static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(5);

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
    /// <summary>Internal note from <see cref="ReconcileMatchAsync"/>: Auto kept HTTPS and the Client should ask before using HTTP.</summary>
    public const string NeedsFallbackAsk = "needs-fallback-ask";
    /// <summary>One plain prompt, no server address, IP or location. A saved name is added by <see cref="FallbackAskText"/>.</summary>
    public const string FallbackAsk = "This server stopped answering securely. Connect without encryption? Your private key would cross the internet unencrypted.";
    /// <summary>Same prompt with the saved server name in {0}.</summary>
    public const string FallbackAskNamed = "{0} stopped answering securely. Connect without encryption? Your private key would cross the internet unencrypted.";
    public const string ConnectAnyway = "Connect anyway";
    public const string NotNow = "Not now";
    /// <summary>Shown after the player chooses Connect anyway, until HTTPS answers again.</summary>
    public const string UsingHttpUntilHttps = "The Client is using HTTP until this server answers on HTTPS again.";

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
    public static SocketsHttpHandler Handler(TimeSpan? timeout = null) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = timeout ?? Timeout,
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
    /// Re-check a saved match URL. Auto prefers HTTPS when it answers with a valid certificate. Once the
    /// saved URL is already HTTPS, Auto never switches to HTTP by itself (the note is <see cref="NeedsFallbackAsk"/>
    /// so the Client can ask first). Manual HTTPS never falls back; manual HTTP never upgrades.
    /// </summary>
    public static async Task<(string Url, string? Note)> ReconcileMatchAsync(string? saved, string? mode, Func<string, CancellationToken, Task<bool>> probe, CancellationToken ct = default)
    {
        var url = ClientRuntime.NormalizeMatchUrl(saved ?? "") ?? (saved ?? "").Trim();
        if (url.Length == 0) return ("", null);
        mode = NormalizeMode(mode);
        var onHttps = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var https = onHttps ? url : MatchCandidate(url);
        var http = onHttps ? HttpCandidate(url) : url;
        if (mode == ModeHttps)
            return (https ?? url, null);
        if (mode == ModeHttp)
            return (http ?? url, null);
        if (https is not null && await probe(https, ct).ConfigureAwait(false))
            return (https, SameUrl(https, url) ? null : SwitchedHttps);
        if (onHttps)
            return (url, NeedsFallbackAsk);
        if (http is not null && SameUrl(http, url))
            return (url, null);
        if (http is not null && await probe(http, ct).ConfigureAwait(false))
            return (http, FellBackHttp);
        return (url, null);
    }

    /// <summary>A saved HTTPS server is probed a second time after a miss, so one slow answer does not trigger the prompt.</summary>
    public static async Task<bool> ProbeHttpsMaybeRetry(string https, bool alreadyOnHttps, Func<string, CancellationToken, Task<bool>> probe, CancellationToken ct)
    {
        if (await probe(https, ct).ConfigureAwait(false)) return true;
        if (!alreadyOnHttps) return false;
        return await probe(https, ct).ConfigureAwait(false);
    }

    /// <summary>The prompt text: the saved name when the operator typed one that is not an address, otherwise "This server".</summary>
    public static string FallbackAskText(string? label)
    {
        var name = ClientRuntime.GivenLabel(label);
        if (name is null || LooksLikeAddress(name)) return FallbackAsk;
        return string.Format(FallbackAskNamed, name);
    }

    /// <summary>True when a saved name looks like a host, IP or URL and must not be shown in the prompt.</summary>
    public static bool LooksLikeAddress(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        if (s.Contains('/') || s.Contains('\\') || s.Contains('@') || s.Contains(':') || s.Contains('.')) return true;
        return System.Net.IPAddress.TryParse(s, out _);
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
    public static async Task<bool> ProbeMatchAsync(string matchUrl, HttpMessageHandler? handler = null, CancellationToken ct = default, TimeSpan? timeout = null)
        => await ProbeMatchOutcomeAsync(matchUrl, handler, ct, timeout).ConfigureAwait(false) == HttpsProbeOutcome.Ok;

    /// <summary>
    /// Like <see cref="ProbeMatchAsync"/>, but says why HTTPS did not answer: a real TLS or certificate failure,
    /// or a passing problem (refused, reset, timed out, DNS, an error status such as 502).
    /// </summary>
    public static async Task<HttpsProbeOutcome> ProbeMatchOutcomeAsync(string matchUrl, HttpMessageHandler? handler = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        // MatchmakerProbe disposes the handler it is given; wrap a caller's handler so it stays open.
        var limit = timeout ?? Timeout;
        var probe = new MatchmakerProbe(handler is null ? Handler(limit) : new LeaveOpenHandler(handler), limit);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(limit);
            var st = await probe.CheckAsync(matchUrl, cts.Token).ConfigureAwait(false);
            // any 200 is not enough (a web server that answers every path would pass): the reply must look like a matchmaker's status
            if (st.State == MatchState.Online && (st.Version is not null || st.Online is not null)) return HttpsProbeOutcome.Ok;
            if (probe.LastError is not null) return HttpsFailure.Classify(probe.LastError, https: IsHttps(matchUrl));
            // an HTTP reply came back (even 502/503/504): the TLS handshake worked
            return HttpsProbeOutcome.Transient;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or ObjectDisposedException
            or IOException or System.Net.Sockets.SocketException)
        {
            return HttpsFailure.Classify(ex, https: IsHttps(matchUrl));
        }
    }

    internal static bool IsHttps(string? url) => (url ?? "").TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>GET {base}/api/v1/servers, the same list endpoint the Client already uses. Certificates are validated.</summary>
    /// <summary>Like <see cref="ProbeMasterAsync"/>, but says why HTTPS did not answer (see <see cref="HttpsFailure"/>).</summary>
    public static async Task<HttpsProbeOutcome> ProbeMasterOutcomeAsync(string masterUrl, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var (ok, error) = await ProbeMasterCoreAsync(masterUrl, handler, ct).ConfigureAwait(false);
        if (ok) return HttpsProbeOutcome.Ok;
        return error is null ? HttpsProbeOutcome.Transient : HttpsFailure.Classify(error, https: IsHttps(ClientMasterList.Normalize(masterUrl)));
    }

    public static async Task<bool> ProbeMasterAsync(string masterUrl, HttpMessageHandler? handler = null, CancellationToken ct = default)
        => (await ProbeMasterCoreAsync(masterUrl, handler, ct).ConfigureAwait(false)).Ok;

    private static async Task<(bool Ok, Exception? Error)> ProbeMasterCoreAsync(string masterUrl, HttpMessageHandler? handler, CancellationToken ct)
    {
        var url = ClientMasterList.Normalize(masterUrl);
        if (string.IsNullOrEmpty(url)) return (false, null);
        var own = handler is null;
        var inner = handler ?? Handler();
        try
        {
            using var http = new HttpClient(inner, disposeHandler: own) { Timeout = Timeout };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            using var res = await http.GetAsync(url + "/api/v1/servers", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return (false, null);
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > ClientMasterList.MaxBytes) return (false, null);
            }
            var reply = JsonSerializer.Deserialize<MasterProbeReply>(ms.ToArray());
            return (string.Equals(reply?.Service, "exvs2-master", StringComparison.Ordinal), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
            or JsonException or IOException or ObjectDisposedException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return (false, ex);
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

/// <summary>The pending Auto HTTPS fallback prompt shown in the Client. No address, IP or location.</summary>
public sealed record HttpsFallbackPrompt(string Id, string? Label, string Message);

/// <summary>What one HTTPS probe found.</summary>
public enum HttpsProbeOutcome
{
    /// <summary>The server answered over HTTPS with a valid certificate.</summary>
    Ok,
    /// <summary>
    /// A passing problem: connection refused or reset, a timeout, a DNS hiccup, or an HTTP error status such as
    /// 502, 503 or 504 (for example while the server restarts). The Client keeps HTTPS and retries quietly.
    /// </summary>
    Transient,
    /// <summary>
    /// A real TLS or certificate failure: a bad, untrusted or expired certificate, a name mismatch, or a
    /// handshake or protocol error. Only this can lead to the "Connect without encryption?" prompt.
    /// </summary>
    TlsFailure,
}

/// <summary>
/// Tells a real TLS or certificate failure apart from a passing connection problem. In .NET 8 a DNS failure or a
/// connection closed before the handshake also reports HttpRequestError.SecureConnectionError, so that flag alone
/// is not enough: a TLS failure needs a System.Security.Authentication.AuthenticationException in the chain (bad,
/// untrusted or expired certificate, name mismatch, corrupt TLS frame, unsupported protocol version).
/// </summary>
public static class HttpsFailure
{
    public static HttpsProbeOutcome Classify(Exception? ex, bool https)
    {
        if (!https || ex is null) return HttpsProbeOutcome.Transient;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException) return HttpsProbeOutcome.TlsFailure;
            if (e is AggregateException agg && agg.InnerExceptions.Any(i => Classify(i, https) == HttpsProbeOutcome.TlsFailure))
                return HttpsProbeOutcome.TlsFailure;
        }
        return HttpsProbeOutcome.Transient;
    }

    /// <summary>Combines the tries of one check: OK if any try answered, TLS failure only if every failed try was one.</summary>
    public static HttpsProbeOutcome Combine(HttpsProbeOutcome a, HttpsProbeOutcome b)
    {
        if (a == HttpsProbeOutcome.Ok || b == HttpsProbeOutcome.Ok) return HttpsProbeOutcome.Ok;
        return a == HttpsProbeOutcome.TlsFailure && b == HttpsProbeOutcome.TlsFailure ? HttpsProbeOutcome.TlsFailure : HttpsProbeOutcome.Transient;
    }
}
