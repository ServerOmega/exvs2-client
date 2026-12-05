using Microsoft.AspNetCore.Http.Features;

namespace Exvs2.CardServer.Http;

/// <summary>
/// Owner API (/owner/v1): a player's launcher, signed in with its card's key, reads and changes that card only.
/// Every request is signed and every response carries X-EXVS2-Signature (docs/ADMIN-API.md §2).
/// </summary>
public static class OwnerApi
{
    public const string SessionItem = "exvs2.owner.session";
    public const string NonceItem = "exvs2.owner.nonce";

    public sealed class ChallengeBody { public string? Lookup { get; set; } }
    public sealed class SessionBody { public string? ChallengeId { get; set; } public string? ClientNonce { get; set; } public string? Proof { get; set; } }
    public sealed class RenameBody { public string? Name { get; set; } public long? Revision { get; set; } }
    public sealed class RoomBody { public uint RoomId { get; set; } }

    private static OwnerSession Session(HttpContext ctx) =>
        ctx.Items[SessionItem] as OwnerSession ?? throw new ApiException(401, "unauthorized", "Sign in with your card first.");

    public static void Map(WebApplication app, OwnerAuth auth, CardOwnerService owner)
    {
        var g = app.MapGroup("/owner/v1");
        g.MapPost("/auth/challenge", async Task<IResult> (HttpContext ctx) => ApiJson.Ok(auth.CreateChallenge((await ApiJson.Body<ChallengeBody>(ctx)).Lookup)));
        g.MapPost("/auth/session", async Task<IResult> (HttpContext ctx) =>
        {
            var b = await ApiJson.Body<SessionBody>(ctx);
            var s = auth.CreateSession(b.ChallengeId, b.ClientNonce, b.Proof, ctx.Connection.RemoteIpAddress?.ToString() ?? "?");
            ctx.Items[SessionItem] = s;
            ctx.Items[NonceItem] = b.ClientNonce;
            return ApiJson.Ok(new SessionDto(s.Id, s.CardId, s.ExpiresAt));
        });
        g.MapPost("/auth/logout", (HttpContext ctx) => { auth.Logout(Session(ctx).Id); return Results.NoContent(); });

        g.MapGet("/me", (HttpContext ctx) => ApiJson.Ok(owner.Get(Session(ctx))));
        g.MapGet("/me/results", (int? limit, HttpContext ctx) => ApiJson.Ok(owner.Results(Session(ctx), limit ?? 30)));
        g.MapPost("/me/name", async Task<IResult> (HttpContext ctx) =>
        {
            var b = await ApiJson.Body<RenameBody>(ctx);
            return ApiJson.Ok(owner.Rename(Session(ctx), b.Name, b.Revision));
        });
        g.MapGet("/me/rooms", async Task<IResult> (HttpContext ctx) => ApiJson.Ok(await owner.Rooms(Session(ctx), ctx.RequestAborted)));
        g.MapPost("/me/rooms/select", async Task<IResult> (HttpContext ctx) =>
            ApiJson.Ok(await owner.SelectRoom(Session(ctx), (await ApiJson.Body<RoomBody>(ctx)).RoomId, ctx.RequestAborted)));
        g.MapPost("/me/rooms/clear", (HttpContext ctx) => ApiJson.Ok(owner.ClearRoom(Session(ctx))));
        g.MapFallback((HttpContext ctx) => ApiJson.Error(ctx, 404, "not_found", "No such owner route."));
    }

    /// <summary>Verifies the request signature (except the sign-in calls), then signs the response with the session key.</summary>
    public static async Task Sign(HttpContext ctx, Func<Task> next, OwnerAuth auth)
    {
        if (ctx.Request.Headers.ContainsKey("Origin")) { await ApiJson.Error(ctx, 403, "browser_refused", "The owner API is not for browsers."); return; }
        var path = ctx.Request.Path;
        bool signIn = path.StartsWithSegments("/owner/v1/auth/challenge") || path.StartsWithSegments("/owner/v1/auth/session");
        if (!signIn)
        {
            var a = ParseAuth(ctx.Request.Headers.Authorization.ToString());
            if (a is null) { await ApiJson.Error(ctx, 401, "unauthorized", "Sign in with your card first."); return; }
            ctx.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: 1024 * 1024);
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            ctx.Request.Body.Position = 0;
            var raw = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? (ctx.Request.Path + ctx.Request.QueryString).ToString();
            try
            {
                ctx.Items[SessionItem] = auth.Verify(a.Value.Session, a.Value.Ts, a.Value.Nonce, a.Value.Sig, ctx.Request.Method, raw, OwnerCrypto.Sha256Hex(ms.ToArray()));
                ctx.Items[NonceItem] = a.Value.Nonce;
            }
            catch (ApiException ex) { await ApiJson.Error(ctx, ex.Status, ex.Code, ex.Message); return; }
        }

        // Buffer the whole reply so it can be signed. Swap the body feature (not just Response.Body) so every writer,
        // stream or pipe, lands in the buffer; restore the server's own feature before sending.
        var originalFeature = ctx.Features.Get<IHttpResponseBodyFeature>()!;
        using var buffer = new MemoryStream();
        var capture = new StreamResponseBodyFeature(buffer, originalFeature);
        ctx.Features.Set<IHttpResponseBodyFeature>(capture);
        try { await next(); await capture.CompleteAsync(); }
        finally { ctx.Features.Set(originalFeature); }
        var bytes = buffer.ToArray();
        if (ctx.Items[SessionItem] is OwnerSession s && ctx.Items[NonceItem] is string nonce)
            ctx.Response.Headers["X-EXVS2-Signature"] = OwnerCrypto.Sign(OwnerAuth.KeyOf(s), OwnerCrypto.ResponseString(ctx.Response.StatusCode, nonce, OwnerCrypto.Sha256Hex(bytes)));
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentLength = bytes.Length;
        await originalFeature.Writer.WriteAsync(bytes);
    }

    internal static (string Session, string Ts, string Nonce, string Sig)? ParseAuth(string header)
    {
        const string scheme = "EXVS2-Card ";
        if (!header.StartsWith(scheme, StringComparison.Ordinal)) return null;
        var parts = header[scheme.Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(p => p.Key, p => p.First()[1], StringComparer.Ordinal);
        return parts.TryGetValue("session", out var s) && parts.TryGetValue("ts", out var t) && parts.TryGetValue("nonce", out var n) && parts.TryGetValue("sig", out var g)
            ? (s, t, n, g) : null;
    }
}
