using System.Security.Cryptography;
using Exvs2.CardServer.AdminProto.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using static Exvs2.CardServer.AdminProto.Http.AdminEndpoints;

namespace Exvs2.CardServer.AdminProto.Http;

/// <summary>
/// Owner API (/owner/v1). May listen on a network address, because a player's card can live on someone else's server.
/// Sign-in proves the caller holds the card's keys; every later request and response is signed (docs/ADMIN-API.md §2).
/// A session can only touch its own card: any other card id is 403.
/// </summary>
public static class OwnerEndpoints
{
    public const string SessionItem = "exvs2.owner.session";
    public const string NonceItem = "exvs2.owner.nonce";

    public sealed class ChallengeBody { public string? Lookup { get; set; } }
    public sealed class SessionBody { public string? ChallengeId { get; set; } public string? ClientNonce { get; set; } public string? Proof { get; set; } }

    private static OwnerAuth.Session Session(HttpContext ctx) => (OwnerAuth.Session)ctx.Items[SessionItem]!;

    /// <summary>The route's card must be the signed-in card.</summary>
    private static int Own(HttpContext ctx, int cardId) => Session(ctx).CardId == cardId ? cardId : throw AdminService.NotYours();

    private static string Client(HttpContext ctx) => AdminEndpoints.Client(ctx);

    public static void Map(WebApplication app, AdminService svc, OwnerAuth auth)
    {
        var g = app.MapGroup("/owner/v1");

        g.MapPost("/auth/challenge", async Task<IResult> (HttpContext ctx) => Ok(auth.CreateChallenge((await Body<ChallengeBody>(ctx)).Lookup)));
        g.MapPost("/auth/session", async Task<IResult> (HttpContext ctx) =>
        {
            var b = await Body<SessionBody>(ctx);
            var s = auth.CreateSession(b.ChallengeId, b.ClientNonce, b.Proof, ctx.Connection.RemoteIpAddress?.ToString() ?? "?");
            // Sign this response with the new session key: proves to the launcher that the server knows the card key too.
            ctx.Items[SessionItem] = s;
            ctx.Items[NonceItem] = b.ClientNonce;
            return Ok(new SessionDto(s.Id, s.CardId, s.ExpiresAt));
        });
        g.MapPost("/auth/logout", IResult (HttpContext ctx) => { auth.Logout(Session(ctx).Id); return Results.NoContent(); });

        g.MapGet("/cards/{cardId:int}", (int cardId, HttpContext ctx) => Ok(svc.GetCard(Own(ctx, cardId))));
        g.MapGet("/cards/{cardId:int}/settings", (int cardId, HttpContext ctx) => Ok(svc.GetSettings(Own(ctx, cardId))));
        g.MapPost("/cards/{cardId:int}/settings/preview", async (int cardId, HttpContext ctx) =>
            Ok(svc.PreviewSettings(Own(ctx, cardId), (await Body<SettingsPreviewBody>(ctx)).Patch, Client(ctx))));

        g.MapGet("/cards/{cardId:int}/teams", (int cardId, HttpContext ctx) => Ok(svc.GetTeams(Own(ctx, cardId))));
        g.MapGet("/cards/{cardId:int}/teams/invitation", (int cardId, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Ok(svc.GetInvitation(Own(ctx, cardId)));
        });
        g.MapPost("/cards/{cardId:int}/teams/preview", async (int cardId, HttpContext ctx) =>
            Ok(svc.PreviewTeam(Own(ctx, cardId), await Body<TeamChangeRequest>(ctx), Client(ctx))));
        g.MapPost("/cards/{cardId:int}/teams/partner-code", (int cardId, HttpContext ctx) =>
        {
            Own(ctx, cardId);
            return Results.Json(new { error = "not_implemented", message = "Cross-server partner codes are not in the prototype.", details = Array.Empty<object>() },
                Json.AdminJson.Options, statusCode: 501);
        });

        g.MapGet("/cards/{cardId:int}/friends", (int cardId, string? list, string? direction, string? search, string? sort, string? order, int? page, int? pageSize, HttpContext ctx) =>
            Ok(svc.GetFriends(Own(ctx, cardId), new FriendQuery(list ?? "friends", direction ?? "all", search, sort ?? "added", order ?? "desc", page ?? 1, pageSize ?? 20))));
        g.MapPost("/cards/{cardId:int}/friends/preview", async (int cardId, HttpContext ctx) =>
            Ok(svc.PreviewFriends(Own(ctx, cardId), await Body<FriendChangeRequest>(ctx), Client(ctx))));

        g.MapGet("/cards/{cardId:int}/audit", (int cardId, int? limit, HttpContext ctx) => Ok(svc.Audit.Query(Own(ctx, cardId), limit ?? 50)));

        g.MapPost("/changes/{previewId}/apply", (string previewId, HttpContext ctx) => Ok(svc.Apply(previewId, Client(ctx), Session(ctx).CardId)));
        g.MapDelete("/changes/{previewId}", (string previewId, HttpContext ctx) => { svc.Discard(previewId, Session(ctx).CardId); return Results.NoContent(); });

        g.MapFallback((HttpContext ctx) => Error(ctx, 404, "not_found", "No such owner route."));
    }

    public sealed class SettingsPreviewBody { public System.Text.Json.Nodes.JsonNode? Patch { get; set; } }

    /// <summary>
    /// Verifies the request signature (everything except the two sign-in routes), then signs the response with the
    /// session key so the launcher can tell a real answer from a tampered one.
    /// </summary>
    public static async Task Sign(HttpContext ctx, Func<Task> next, OwnerAuth auth)
    {
        if (ctx.Request.Headers.ContainsKey("Origin")) { await Error(ctx, 403, "browser_refused", "The owner API is not for browsers."); return; }
        var path = ctx.Request.Path;
        bool signIn = path.StartsWithSegments("/owner/v1/auth/challenge") || path.StartsWithSegments("/owner/v1/auth/session");

        if (!signIn)
        {
            var a = ParseAuth(ctx.Request.Headers.Authorization.ToString());
            if (a is null) { await Error(ctx, 401, "unauthorized", "Sign in with your card first."); return; }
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
            catch (AdminException ex) { await Error(ctx, ex.Status, ex.Code, ex.Message); return; }
        }

        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try { await next(); await ctx.Response.BodyWriter.FlushAsync(); }
        finally { ctx.Response.Body = original; }

        var bytes = buffer.ToArray();
        if (ctx.Items[SessionItem] is OwnerAuth.Session s && ctx.Items[NonceItem] is string nonce)
            ctx.Response.Headers["X-EXVS2-Signature"] = OwnerCrypto.Sign(s.Key, OwnerCrypto.ResponseString(ctx.Response.StatusCode, nonce, OwnerCrypto.Sha256Hex(bytes)));
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes);
    }

    /// <summary>Authorization: EXVS2-Card session=..., ts=..., nonce=..., sig=...</summary>
    internal static (string Session, string Ts, string Nonce, string Sig)? ParseAuth(string header)
    {
        const string scheme = "EXVS2-Card ";
        if (!header.StartsWith(scheme, StringComparison.Ordinal)) return null;
        var parts = header[scheme.Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        return parts.TryGetValue("session", out var s) && parts.TryGetValue("ts", out var t) && parts.TryGetValue("nonce", out var n) && parts.TryGetValue("sig", out var g)
            ? (s, t, n, g) : null;
    }
}
