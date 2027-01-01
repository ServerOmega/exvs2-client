using System.Net.Http;
using System.Net.Http.Json;
using System.Text;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// <c>POST {matchmaker}/moderation/v1/check</c>. The connection address is checked by the server.
/// An access code and a pilot id are optional. HTTP 404 (an older server) and a failed call are not bans.
/// </summary>
public static class ModerationCheck
{
    public const int MaxBody = 8192;

    /// <summary>The matchmaker origin for a match URL (<c>http://host:28090/match</c> → <c>http://host:28090</c>). Null when it is not an http(s) URL.</summary>
    public static string? BaseUrl(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl) || !Uri.TryCreate(matchUrl.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return null;
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/match", StringComparison.OrdinalIgnoreCase)) path = path[..^"/match".Length];
        return $"{u.Scheme}://{u.Authority}{path}";
    }

    public static async Task<ModerationRead> PostAsync(HttpClient http, string matchUrl, string? accessCode, uint pilotId, CancellationToken ct)
    {
        var b = BaseUrl(matchUrl);
        if (b is null) return new(ModerationReadKind.Failed, null);
        var payload = new Dictionary<string, object>();
        var code = (accessCode ?? "").Trim();
        if (code.Length > 0) payload["accessCode"] = code;
        if (pilotId > 0) payload["pilotId"] = pilotId;
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/moderation/v1/check")
        {
            Content = JsonContent.Create(payload),
        };
        try
        {
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = await ReadBodyAsync(resp, ct).ConfigureAwait(false);
            var read = ModerationText.Read(resp, body);
            if (read.Kind == ModerationReadKind.Unsupported) return read;
            var signed = req.Options.TryGetValue(MmSignatureHandler.SignedOkKey, out var ok) && ok;
            var httpUrl = Uri.TryCreate(matchUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme == "http";
            // Unsigned HTTP answers are not trusted. A clear needs a signed reply.
            if (httpUrl && !signed) return new(ModerationReadKind.Failed, null);
            if (read.Kind == ModerationReadKind.Clear && !signed) return new(ModerationReadKind.Failed, null);
            return read;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return new(ModerationReadKind.Failed, null);
        }
    }

    static async Task<string> ReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            await using var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[2048];
            int n;
            while ((n = await st.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxBody) break;
                ms.Write(buf, 0, n);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or ObjectDisposedException)
        {
            if (ct.IsCancellationRequested) throw;
            return "";
        }
    }
}
