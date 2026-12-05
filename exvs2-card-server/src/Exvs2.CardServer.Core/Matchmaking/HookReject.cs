using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// Reads a matchmaker 403 that carries <see cref="HookReport.ReasonHeader"/> so the Client can show the body
/// message as-is and not treat it as a rejected tag key (docs/HOOK-MATCHMAKER.md).
/// </summary>
public static class HookReject
{
    public const string DefaultMessage = "Your Client or hook is out of date. Update the Client to play online.";
    public const int MaxMessageChars = 300;

    private static volatile string? _remembered;

    /// <summary>The most recent hook-required message from this process, or null after a later successful
    /// presence or room create/join/register. Safe to show in the UI as-is.</summary>
    public static string? Remembered => _remembered;

    public static void ClearRemembered() => _remembered = null;

    public static bool IsHookRefuse(HttpResponseMessage r)
        => r.StatusCode == System.Net.HttpStatusCode.Forbidden
           && r.Headers.TryGetValues(HookReport.ReasonHeader, out var v)
           && v.Any(x => !string.IsNullOrWhiteSpace(x));

    public static string? Reason(HttpResponseMessage r)
        => r.Headers.TryGetValues(HookReport.ReasonHeader, out var v) ? v.FirstOrDefault() : null;

    public static string CleanMessage(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0 || s.Length > MaxMessageChars) return DefaultMessage;
        if (s.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')) return DefaultMessage;
        return s;
    }

    public static string ParseBody(string? body)
    {
        var text = (body ?? "").Trim();
        if (text.Length == 0) return DefaultMessage;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    return CleanMessage(m.GetString());
            }
        }
        catch (JsonException) { }
        return text.StartsWith('{') || text.StartsWith('[') ? DefaultMessage : CleanMessage(text);
    }

    public static async Task<string> MessageAsync(HttpResponseMessage r, CancellationToken ct = default)
    {
        if (!IsHookRefuse(r)) return DefaultMessage;
        try { return ParseBody(await r.Content.ReadAsStringAsync(ct)); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException or IOException)
        { return DefaultMessage; }
    }

    internal static void Observe(HttpRequestMessage request, HttpResponseMessage response, string? message)
    {
        if (IsHookRefuse(response) && message is not null)
        {
            _remembered = message;
            return;
        }
        if (response.IsSuccessStatusCode && IsGuarded(request))
            _remembered = null;
    }

    static bool IsGuarded(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri is null) return false;
        var p = request.RequestUri.AbsolutePath.TrimEnd('/');
        return p.EndsWith("/tag/presence", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/tag/rooms", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/tag/rooms/join", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/tag/rooms/register", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Records hook-required 403s from matchmaker replies already wrapped by <see cref="MmHttp.Signed"/>.</summary>
public sealed class HookRejectHandler : DelegatingHandler
{
    public HookRejectHandler(HttpMessageHandler inner) : base(inner) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var r = await base.SendAsync(request, cancellationToken);
        string? msg = null;
        if (HookReject.IsHookRefuse(r))
        {
            // Buffer so later readers can still get the body.
            var text = await r.Content.ReadAsStringAsync(cancellationToken);
            msg = HookReject.ParseBody(text);
            var content = new StringContent(text, Encoding.UTF8, r.Content.Headers.ContentType?.MediaType ?? "application/json");
            foreach (var h in r.Content.Headers)
            {
                if (string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    continue;
                content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
            r.Content = content;
        }
        HookReject.Observe(request, r, msg);
        return r;
    }
}
