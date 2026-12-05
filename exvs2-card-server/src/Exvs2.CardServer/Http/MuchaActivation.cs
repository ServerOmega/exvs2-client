using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Http;

/// <summary>
/// Test Menu → Network → Activation posts on the game listener. Observed paths and JSON property names only
/// (Status, Message, Otk, Uuid, ExpiredAt, Signature). Off by default (404). Enabled replies are ephemeral
/// placeholders generated per request — no certificates, no shared secrets, nothing stored.
/// </summary>
public static class MuchaActivation
{
    public const string Prefix = "/mucha_activation";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static bool IsPath(PathString path) =>
        path.StartsWithSegments(Prefix, StringComparison.OrdinalIgnoreCase);

    public static async Task Handle(HttpContext http, bool enabled)
    {
        if (!enabled || !HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = 404;
            return;
        }
        var rest = http.Request.Path.Value ?? "";
        var slash = rest.LastIndexOf('/');
        var action = slash >= 0 ? rest[(slash + 1)..] : rest;
        // Drain whatever the cab sent so the connection stays clean; the body is not kept.
        try { http.Request.EnableBuffering(); await http.Request.Body.CopyToAsync(Stream.Null, http.RequestAborted); }
        catch (IOException) { /* closed early */ }

        object body;
        if (action.Equals("otk", StringComparison.OrdinalIgnoreCase))
        {
            body = new
            {
                Status = 200,
                Message = "",
                Otk = RandomNumberGenerator.GetInt32(10_000_000, 99_999_999),
                Uuid = Guid.NewGuid().ToString(),
                ExpiredAt = DateTime.UtcNow.AddMinutes(10).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            };
        }
        else if (action.Equals("signature", StringComparison.OrdinalIgnoreCase))
        {
            body = new { Status = 200, Message = "", Signature = 1 };
        }
        else
        {
            http.Response.StatusCode = 404;
            return;
        }
        http.Response.StatusCode = 200;
        http.Response.ContentType = "application/json; charset=utf-8";
        await http.Response.WriteAsync(JsonSerializer.Serialize(body, Json), http.RequestAborted);
    }
}
