using System.Text.Json;
using Exvs2.CardServer.AdminProto.Json;
using Exvs2.CardServer.AdminProto.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Exvs2.CardServer.AdminProto.Http;

/// <summary>
/// Operator API (/admin/v1, loopback only, operator token). Server operations only: it can't read or change a player's
/// settings, teams or friends. The one card action, clearing a stuck session, is audited and the owner sees it.
/// </summary>
public static class AdminEndpoints
{
    public static Task Error(HttpContext ctx, int status, string code, string message, object? details = null)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = code, message, details = details ?? Array.Empty<object>() }, AdminJson.Options));
    }

    public static IResult Ok(object value) => Results.Json(value, AdminJson.Options);

    public static string Client(HttpContext ctx)
    {
        var c = ctx.Request.Headers["X-Admin-Client"].ToString();
        return string.IsNullOrWhiteSpace(c) ? "unknown" : new string(c.Where(ch => !char.IsControl(ch)).Take(64).ToArray());
    }

    public static async Task<T> Body<T>(HttpContext ctx)
    {
        try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, AdminJson.Options) ?? throw new JsonException("empty body"); }
        catch (JsonException ex) { throw new AdminException(400, "bad_request", "The request body is not valid: " + (ex.Path ?? "body") + "."); }
    }

    /// <summary>Turns <see cref="AdminException"/> into the shared error shape.</summary>
    public static async Task Errors(HttpContext ctx, Func<Task> next)
    {
        try { await next(); }
        catch (AdminException ex) when (!ctx.Response.HasStarted) { await Error(ctx, ex.Status, ex.Code, ex.Message, ex.Details); }
    }

    public static void Map(WebApplication app, AdminService svc, bool demo)
    {
        var g = app.MapGroup("/admin/v1");
        g.MapGet("/health", () => Ok(new { status = "ok", version = typeof(AdminEndpoints).Assembly.GetName().Version?.ToString() ?? "0", api = 2 }));

        g.MapGet("/cards", (string? search, int? page, int? pageSize) => Ok(svc.ListCards(search, page ?? 1, pageSize ?? 50)));
        g.MapGet("/cards/{cardId:int}", (int cardId) => Ok(svc.GetCard(cardId)));
        g.MapPost("/cards/{cardId:int}/unlock", (int cardId, HttpContext ctx) => { svc.UnlockCard(cardId, Client(ctx)); return Ok(svc.GetCard(cardId)); });

        // Anything else under a card is player data: the operator token is refused, on purpose and with a clear reason.
        g.Map("/cards/{cardId:int}/{**rest}", (HttpContext ctx) =>
            Error(ctx, 403, "operator_cannot_edit_cards", "The operator token can't read or change a player's settings, teams or friends. Only the card's owner can."));

        g.MapGet("/audit", (int? cardId, int? limit) => Ok(svc.Audit.Query(cardId, limit ?? 50)));
        g.MapPost("/backups", () =>
            Results.Json(new { error = "not_implemented", message = "Backups are not in the prototype (the store is in memory).", details = Array.Empty<object>() }, AdminJson.Options, statusCode: 501));

        if (demo)
        {
            // Prototype only: stands in for the game protocol's session open / close so the in-use lock can be demoed.
            g.MapPost("/dev/cards/{cardId:int}/in-use/{state:bool}", (int cardId, bool state) => { svc.SetInUse(cardId, state); return Results.NoContent(); });
        }
        g.MapFallback((HttpContext ctx) => Error(ctx, 404, "not_found", "No such admin route."));
    }
}
