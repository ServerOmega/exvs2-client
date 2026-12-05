using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Exvs2.CardServer.AdminProto.Http;

public static class TokenFile
{
    public const string FileName = "admin.token";

    /// <summary>Reads the admin token, creating it (32 random bytes, base64url, mode 0600 on Unix) when the file is missing.
    /// An existing empty file is an error: the operator must fix it rather than run with no token.</summary>
    public static string LoadOrCreate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            var t = File.ReadAllText(path).Trim();
            if (t.Length < 16) throw new InvalidOperationException($"{FileName} in the data directory is empty or too short. Delete it to create a new one.");
            return t;
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(path, opts))
        using (var w = new StreamWriter(fs, new UTF8Encoding(false))) w.Write(token);
        return token;
    }
}

public static class LoopbackRules
{
    public static bool IsLoopbackHost(string host)
    {
        host = host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>The admin URL must be http on a loopback address (docs/ADMIN-API.md §1).</summary>
    public static Uri RequireLoopbackUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("The admin URL must be an http:// URL.");
        if (!IsLoopbackHost(u.Host))
            throw new InvalidOperationException("The admin API only listens on loopback (127.0.0.1, ::1 or localhost).");
        return u;
    }
}

/// <summary>Loopback-only, no browsers, bearer token. Runs before every admin route except /health.</summary>
public sealed class AdminAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly byte[] _tokenHash;

    public AdminAuthMiddleware(RequestDelegate next, string token)
    { _next = next; _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token)); }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
        { await AdminEndpoints.Error(ctx, 403, "not_loopback", "The admin API only answers this computer."); return; }
        if (!LoopbackRules.IsLoopbackHost(ctx.Request.Host.Host))
        { await AdminEndpoints.Error(ctx, 403, "bad_host", "Unexpected Host header."); return; }
        if (ctx.Request.Headers.ContainsKey("Origin"))
        { await AdminEndpoints.Error(ctx, 403, "browser_refused", "The admin API is not for browsers."); return; }

        if (ctx.Request.Path.StartsWithSegments("/admin/v1/health")) { await _next(ctx); return; }

        var auth = ctx.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        var given = auth.StartsWith(prefix, StringComparison.Ordinal) ? auth[prefix.Length..].Trim() : "";
        var givenHash = SHA256.HashData(Encoding.UTF8.GetBytes(given));
        if (given.Length == 0 || !CryptographicOperations.FixedTimeEquals(givenHash, _tokenHash))
        { await AdminEndpoints.Error(ctx, 401, "unauthorized", "Missing or wrong admin token."); return; }
        await _next(ctx);
    }
}
