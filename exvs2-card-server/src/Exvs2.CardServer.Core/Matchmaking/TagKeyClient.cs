using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>[2026-11-22 tag keys] What happened when this Client asked a matchmaker for its own /tag key.</summary>
public enum TagKeyStatus
{
    /// <summary>Got a key (or the saved one is still good).</summary>
    Ok,
    /// <summary>The matchmaker is invite-only: the user has to type the operator's invite code.</summary>
    NeedsInvite,
    /// <summary>The invite code was wrong, used up or expired.</summary>
    InviteInvalid,
    /// <summary>The matchmaker hands out no keys (legacy-only): a pasted shared secret is the only way.</summary>
    Closed,
    /// <summary>An older matchmaker without /tag/keys: a pasted shared secret is the only way.</summary>
    Unsupported,
    /// <summary>The operator blocked this Client's key.</summary>
    Revoked,
    /// <summary>Server id already registered there (not used by this Client, which sends 0).</summary>
    Taken,
    RateLimited,
    Full,
    Unreachable,
    Error,
}

public sealed record TagKeyResult(TagKeyStatus Status, string? Key = null, string? Message = null)
{
    /// <summary>The word the web page shows for this result (never the key).</summary>
    public string Word => TagKeyClient.StatusWord(Status);
}

/// <summary>
/// [2026-11-22 tag keys] Talks to the matchmaker's key registration (exvs2-lobbies docs/TAG-KEYS.md):
/// GET {tag}/keys/info, POST {tag}/keys/register, GET {tag}/keys/check. The key goes in the same X-Tag-Secret header
/// as a pasted shared secret, so everything else is unchanged. Keys and invite codes are never logged.
/// </summary>
public static class TagKeyClient
{
    public const string Header = "X-Tag-Secret";
    public const string KeyPrefix = "tk1.";

    /// <summary>A saved secret that is this Client's own key (as opposed to a pasted shared secret).</summary>
    public static bool IsOwnKey(string? secret) => secret is not null && secret.Trim().StartsWith(KeyPrefix, StringComparison.Ordinal);

    public static string StatusWord(TagKeyStatus s) => s switch
    {
        TagKeyStatus.Ok => "own-key",
        TagKeyStatus.NeedsInvite => "needs-invite",
        TagKeyStatus.InviteInvalid => "invite-invalid",
        TagKeyStatus.Closed => "needs-shared-secret",
        TagKeyStatus.Unsupported => "needs-shared-secret",
        TagKeyStatus.Revoked => "blocked",
        TagKeyStatus.Taken => "taken",
        TagKeyStatus.RateLimited => "rate-limited",
        TagKeyStatus.Full => "full",
        TagKeyStatus.Unreachable => "unreachable",
        _ => "error",
    };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Ask for this Client's own key. <paramref name="current"/>: a saved key to rotate, if any.</summary>
    public static async Task<TagKeyResult> RegisterAsync(HttpClient http, string tagBaseUrl, string label, string? invite, string? current, CancellationToken ct)
    {
        var url = tagBaseUrl.TrimEnd('/') + "/keys/register";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { serverId = 0, label, invite = string.IsNullOrWhiteSpace(invite) ? null : invite.Trim() }),
        };
        if (!string.IsNullOrWhiteSpace(current)) req.Headers.TryAddWithoutValidation(Header, current.Trim());
        try
        {
            using var r = await http.SendAsync(req, ct);
            if (r.StatusCode == HttpStatusCode.NotFound || r.StatusCode == HttpStatusCode.MethodNotAllowed) return new(TagKeyStatus.Unsupported);
            if (r.StatusCode == HttpStatusCode.TooManyRequests) return new(TagKeyStatus.RateLimited, Message: "Too many tries from this address. Try again later.");
            JsonElement body = default;
            try
            {
                var text = await r.Content.ReadAsStringAsync(ct);
                if (text.Length is > 0 and < 16_384) body = JsonSerializer.Deserialize<JsonElement>(text, Json);
            }
            catch (JsonException) { }
            string? Str(string n) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (r.IsSuccessStatusCode)
            {
                var key = Str("key");
                return IsOwnKey(key) && key!.Length <= 4096 && !key.Any(char.IsControl) ? new(TagKeyStatus.Ok, key) : new(TagKeyStatus.Error, Message: "The matchmaker's answer had no key.");
            }
            var msg = Str("message");
            if (msg is { Length: > 200 }) msg = msg[..200];
            return Str("error") switch
            {
                "invite-required" => new(TagKeyStatus.NeedsInvite, Message: msg),
                "invite-invalid" => new(TagKeyStatus.InviteInvalid, Message: msg),
                "registration-closed" => new(TagKeyStatus.Closed, Message: msg),
                "revoked" => new(TagKeyStatus.Revoked, Message: msg),
                "server-id-taken" => new(TagKeyStatus.Taken, Message: msg),
                "full" => new(TagKeyStatus.Full, Message: msg),
                _ => new(TagKeyStatus.Error, Message: msg ?? $"The matchmaker answered {(int)r.StatusCode}."),
            };
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException) && !ct.IsCancellationRequested)
        {
            return new(TagKeyStatus.Unreachable, Message: "Couldn't reach the matchmaker.");
        }
    }

    /// <summary>GET {tag}/keys/info mode: "open", "invite" or "legacy-only". Null when the matchmaker is older, unreachable, or the body has no mode.</summary>
    public static async Task<string?> InfoModeAsync(HttpClient http, string tagBaseUrl, CancellationToken ct)
    {
        try
        {
            using var r = await http.GetAsync(tagBaseUrl.TrimEnd('/') + "/keys/info", ct);
            if (!r.IsSuccessStatusCode) return null;
            var e = await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("mode", out var m) || m.ValueKind != JsonValueKind.String) return null;
            var mode = m.GetString();
            return mode is "open" or "invite" or "legacy-only" ? mode : null;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException or JsonException or NotSupportedException) && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>"valid" / "revoked" / "unknown" / "shared" for the saved secret; null when the matchmaker can't tell (old or unreachable).</summary>
    public static async Task<string?> CheckAsync(HttpClient http, string tagBaseUrl, string secret, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, tagBaseUrl.TrimEnd('/') + "/keys/check");
        req.Headers.TryAddWithoutValidation(Header, secret.Trim());
        try
        {
            using var r = await http.SendAsync(req, ct);
            if (!r.IsSuccessStatusCode) return null;
            var e = await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException or JsonException or NotSupportedException) && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
