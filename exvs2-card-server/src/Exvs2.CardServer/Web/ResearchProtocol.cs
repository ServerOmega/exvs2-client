using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Play;

namespace Exvs2.CardServer.Web;

internal sealed record ResearchSeat(string SeatId, string? Pk, string? Sk, bool Cpu);
internal sealed record ResearchSession(uint RoomId, string MatchId, string ObserverSeatId, string UploadToken,
    DateTimeOffset ExpiresAt, IReadOnlyList<ResearchSeat> Seats);
internal sealed record ResearchLink(string PeerSeatId, uint? RttMs, uint? MaxRttMs);
internal sealed record ResearchCohort(string ClientVersion)
{
    public string? HookVersion { get; init; }
    public string? HookSha256 { get; init; }
    public string? HookIdentitySource { get; init; }
    public string? SettingsSha256 { get; init; }
    public int? SettingsHashVersion { get; init; }
    public string? NetcodeProfile { get; init; }
    public int? NetProto { get; init; }
    public bool? NetActive { get; init; }
    public string? PlayerRegion { get; init; }
    public string? Connection { get; init; }
    public bool? ConfigurationChanged { get; init; }
    public string? ConfigurationSource { get; init; }
}
internal sealed record ResearchReport(string ReportId, string MatchId, string ObserverSeatId, string Outcome)
{
    public int Version => 1;
    public bool SharingEnabled => true;
    public string? EndSource { get; init; }
    public string? DelayCoverage { get; init; }
    public string? DelayMeasurementSource { get; init; }
    public ResearchCohort? Cohort { get; init; }
    public uint? ElapsedSeconds { get; init; }
    public uint? InputDelayFrames { get; init; }
    public uint? StartDelayFrames { get; init; }
    public string? DelaySource { get; init; }
    public uint? StallEvents { get; init; }
    public uint? StallFrames { get; init; }
    public IReadOnlyList<ResearchLink> Links { get; init; } = Array.Empty<ResearchLink>();
}

internal sealed class ResearchProtocol : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly HttpClient _http;
    private readonly Dictionary<string, (DateTimeOffset Until, bool Enabled)> _discovery = new(StringComparer.Ordinal);
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    internal string Status { get; private set; } = "Research checks begin with a new online match.";

    internal ResearchProtocol(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 64 * 1024 };
    }

    internal static string? Origin(string? matchUrl)
    {
        if (!Uri.TryCreate(matchUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps
            || u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0) return null;
        return u.GetLeftPart(UriPartial.Authority);
    }

    internal static bool Id(string? id) => id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool Capability(string? token) => token is { Length: >= 16 and <= 256 } &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool True(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static bool V1(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) && i == 1;

    internal async Task<bool> SupportedAsync(string origin, CancellationToken ct)
    {
        lock (_discovery)
        {
            if (_discovery.TryGetValue(origin, out var known) && known.Until > Now()) return known.Enabled;
            if (_discovery.Count >= 128) _discovery.Clear();
            _discovery[origin] = (Now().AddMinutes(10), false);
        }
        try
        {
            using var response = await _http.GetAsync(origin + "/status", ct);
            var o = response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) : null;
            var r = o?["research"];
            var enabled = V1(r?["version"]) && S(r?["sessionPath"]) == "/research/v1/session";
            lock (_discovery) _discovery[origin] = (Now().AddMinutes(10), enabled);
            Status = enabled ? "Research is supported for this matchmaker." : "This matchmaker does not advertise research v1; research skipped for ten minutes.";
            return enabled;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            Status = "Research discovery failed; research skipped for ten minutes.";
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Status = "Research discovery timed out; research skipped for ten minutes.";
            return false;
        }
    }

    internal async Task<ResearchSession?> EnrollAsync(string origin, uint pilot, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, origin + "/research/v1/session")
        { Content = Content(new { version = 1, sharingEnabled = true, pilotId = pilot }) };
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
            {
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) Unsupported(origin);
                Status = "Research session unavailable; this match will not upload research.";
                return null;
            }
            var session = ParseSession(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)), pilot, Now());
            Status = session is null ? "Research session was invalid; this match will not upload research." : "Research session enrolled.";
            return session;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            Status = "Research enrollment failed; this match will not upload research.";
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Status = "Research enrollment timed out; this match will not upload research.";
            return null;
        }
    }

    internal static ResearchSession? ParseSession(JsonNode? o, uint pilot, DateTimeOffset now)
    {
        if (o is not JsonObject || !V1(o["version"]) || !True(o["ok"]) ||
            o["roomId"] is not JsonValue roomValue || !roomValue.TryGetValue<uint>(out var room) || room == 0 ||
            !Id(S(o["matchId"])) || !Id(S(o["observerSeatId"])) ||
            S(o["reportPath"]) != "/research/v1/report" || S(o["withdrawPath"]) != "/research/v1/withdraw" ||
            !DateTimeOffset.TryParse(S(o["expiresAt"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
            expiry <= now || expiry > now.AddHours(25) ||
            !Capability(S(o["uploadToken"])) ||
            o["seats"] is not JsonArray seats || seats.Count is < 1 or > 4) return null;
        var parsed = new List<ResearchSeat>();
        foreach (var item in seats)
        {
            if (item is not JsonObject seat || !Id(S(seat["seatId"]))) return null;
            var pk = S(seat["pk"]); var sk = S(seat["sk"]);
            if ((pk is not null && !MatchShare.IsKey(pk)) || (sk is not null && !MatchShare.IsKey(sk))) return null;
            parsed.Add(new(S(seat["seatId"])!, pk, sk, True(seat["cpu"])));
        }
        var observer = S(o["observerSeatId"])!;
        if (parsed.Select(s => s.SeatId).Distinct().Count() != parsed.Count ||
            parsed.Count(s => s.SeatId == observer && !s.Cpu && s.Pk == SeatKeys.Pilot(room, pilot)) != 1 ||
            parsed.Where(s => s.Sk is not null).GroupBy(s => s.Sk).Any(g => g.Count() > 1)) return null;
        return new(room, S(o["matchId"])!, observer, S(o["uploadToken"])!, expiry, parsed);
    }

    internal async Task<ResearchSendResult> SendAsync(ResearchOutbox.Item item, CancellationToken ct)
    {
        using var request = Authorized(item.Destination + "/research/v1/report", item.Capability,
            new StringContent(item.Body, Encoding.UTF8, "application/json"));
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var ack = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
                if (V1(ack?["version"]) && True(ack?["ok"]) && (S(ack?["status"]) is "stored" or "duplicate") &&
                    S(ack?["reportId"]) == item.ReportId)
                {
                    Status = "Research summary committed by the server.";
                    return new(ResearchSendStatus.Accepted);
                }
                Status = "Research acknowledgment was invalid; the same summary will be retried.";
                return new(ResearchSendStatus.Retry);
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                Unsupported(item.Destination);
                return new(ResearchSendStatus.Unsupported);
            }
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
            {
                Status = "Research upload is temporarily unavailable; the same summary will retry.";
                return new(ResearchSendStatus.Retry, RetryAfter(response));
            }
            Status = "The server refused a research summary; it will not be retried.";
            return new(ResearchSendStatus.Refused);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        { Status = "Research upload failed; the same summary will retry."; return new(ResearchSendStatus.Retry); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { Status = "Research upload timed out; the same summary will retry."; return new(ResearchSendStatus.Retry); }
    }

    internal async Task<bool> WithdrawAsync(string origin, string token, string match, string observer, CancellationToken ct)
    {
        using var request = Authorized(origin + "/research/v1/withdraw", token,
            Content(new { version = 1, matchId = match, observerSeatId = observer }));
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK) return false;
            var ack = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            return V1(ack?["version"]) && True(ack?["ok"]) && S(ack?["status"]) == "withdrawn";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private void Unsupported(string origin)
    {
        lock (_discovery) _discovery[origin] = (Now().AddMinutes(10), false);
        Status = "This server does not support research v1; research skipped for ten minutes.";
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } at ? at - Now() : null);

    private static StringContent Content<T>(T value) => new(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json");
    private static HttpRequestMessage Authorized(string url, string token, HttpContent body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
    public void Dispose() => _http.Dispose();
}
