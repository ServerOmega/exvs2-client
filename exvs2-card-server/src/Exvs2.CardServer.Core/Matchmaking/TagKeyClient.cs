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
    /// <summary>[2026-12-13] The server already holds its limit of keys from this address (429 source-full): old keys of
    /// this Client can be removed with <see cref="TagKeyClient.ListOwnAsync"/> / <see cref="TagKeyClient.RevokeOwnAsync"/>.</summary>
    SourceFull,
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
        TagKeyStatus.SourceFull => "source-full",
        TagKeyStatus.Full => "full",
        TagKeyStatus.Unreachable => "unreachable",
        _ => "error",
    };

    /// <summary>The one plain line shown when a server has its limit of keys from this address.</summary>
    public const string SourceFullMessage = "This server has too many keys from your address. Open Manage my keys to remove old ones.";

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
            JsonElement body = default;
            try
            {
                var text = await r.Content.ReadAsStringAsync(ct);
                if (text.Length is > 0 and < 16_384) body = JsonSerializer.Deserialize<JsonElement>(text, Json);
            }
            catch (JsonException) { }
            string? Str(string n) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            // 429 is two different things: the server's per-address key limit (JSON error "source-full", fixable by the
            // player) or the hourly registration rate limit (no such body; just wait)
            if (r.StatusCode == HttpStatusCode.TooManyRequests)
                return Str("error") == "source-full" ? new(TagKeyStatus.SourceFull, Message: SourceFullMessage)
                    : new(TagKeyStatus.RateLimited, Message: "Too many tries from this address. Try again later.");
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

    // ------------------------------------------------------------------ [2026-12-13] manage this Client's own keys

    /// <summary>One of the keys the matchmaker holds from this address. Never the key itself.</summary>
    public sealed record OwnKey(string Id, string Name, DateTimeOffset? CreatedUtc, DateTimeOffset? LastSeenUtc, bool Current, bool InUse);

    public enum OwnKeysStatus { Ok, Unsupported, Closed, RateLimited, Unreachable, Error }

    public sealed record OwnKeysResult(OwnKeysStatus Status, IReadOnlyList<OwnKey> Keys, int Max = 0, int Revoked = 0, int SkippedInUse = 0, int SkippedCurrent = 0, string? Message = null);

    private static readonly OwnKey[] NoKeys = Array.Empty<OwnKey>();

    private static OwnKeysResult Failed(HttpStatusCode code, string? error) => code switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => new(OwnKeysStatus.Unsupported, NoKeys),
        HttpStatusCode.TooManyRequests => new(OwnKeysStatus.RateLimited, NoKeys),
        HttpStatusCode.Forbidden when error == "registration-closed" => new(OwnKeysStatus.Closed, NoKeys),
        _ => new(OwnKeysStatus.Error, NoKeys, Message: $"The matchmaker answered {(int)code}."),
    };

    private static string? Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int Int(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
    private static bool Bool(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static DateTimeOffset? Date(JsonElement e, string n) => Str(e, n) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static async Task<JsonElement> ReadBody(HttpResponseMessage r, CancellationToken ct)
    {
        try
        {
            var text = await r.Content.ReadAsStringAsync(ct);
            if (text.Length is > 0 and < 65_536) return JsonSerializer.Deserialize<JsonElement>(text, Json);
        }
        catch (JsonException) { }
        return default;
    }

    /// <summary>GET {tag}/keys/mine: the keys this matchmaker holds from this address. <paramref name="current"/>: this
    /// Client's own saved key, so the matchmaker can mark it (and find the right address after a change).</summary>
    public static async Task<OwnKeysResult> ListOwnAsync(HttpClient http, string tagBaseUrl, string? current, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, tagBaseUrl.TrimEnd('/') + "/keys/mine");
        if (IsOwnKey(current)) req.Headers.TryAddWithoutValidation(Header, current!.Trim());
        try
        {
            using var r = await http.SendAsync(req, ct);
            var body = await ReadBody(r, ct);
            if (!r.IsSuccessStatusCode) return Failed(r.StatusCode, Str(body, "error"));
            var rows = new List<OwnKey>();
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("keys", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var k in arr.EnumerateArray().Take(500))
                {
                    var id = Str(k, "id");
                    if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || id.Any(char.IsControl)) continue;
                    var name = (Str(k, "name") ?? "").Where(c => !char.IsControl(c)).ToArray();
                    rows.Add(new OwnKey(id, new string(name, 0, Math.Min(name.Length, 60)), Date(k, "createdUtc"), Date(k, "lastSeenUtc"), Bool(k, "current"), Bool(k, "inUse")));
                }
            return new(OwnKeysStatus.Ok, rows, Int(body, "max"));
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException) && !ct.IsCancellationRequested)
        {
            return new(OwnKeysStatus.Unreachable, NoKeys, Message: "Couldn't reach the matchmaker.");
        }
    }

    /// <summary>POST {tag}/keys/revoke: remove some of this address's keys. The matchmaker never removes the one in
    /// <paramref name="current"/>, and skips keys seen in the last few minutes unless <paramref name="includeInUse"/>.</summary>
    public static async Task<OwnKeysResult> RevokeOwnAsync(HttpClient http, string tagBaseUrl, string? current, IReadOnlyCollection<string> ids, bool includeInUse, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, tagBaseUrl.TrimEnd('/') + "/keys/revoke")
        {
            Content = JsonContent.Create(new { ids, includeInUse }),
        };
        if (IsOwnKey(current)) req.Headers.TryAddWithoutValidation(Header, current!.Trim());
        try
        {
            using var r = await http.SendAsync(req, ct);
            var body = await ReadBody(r, ct);
            if (!r.IsSuccessStatusCode) return Failed(r.StatusCode, Str(body, "error"));
            return new(OwnKeysStatus.Ok, NoKeys, Revoked: Int(body, "revoked"), SkippedInUse: Int(body, "skippedInUse"), SkippedCurrent: Int(body, "skippedCurrent"));
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException) && !ct.IsCancellationRequested)
        {
            return new(OwnKeysStatus.Unreachable, NoKeys, Message: "Couldn't reach the matchmaker.");
        }
    }
}
