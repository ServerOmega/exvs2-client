using System.Text.Json;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Replays and result screenshots uploaded by cabs (<see cref="CabUploads"/>): the operator sees all,
/// a signed-in card owner only their own card's. Read-only downloads; no card or pilot ids in the JSON.
/// </summary>
public static class ClientUploads
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        CabUploads Up() => ctx.Game.Uploads ?? throw new ApiException(404, "not_found", "Uploads aren't available.");
        long? Viewer(HttpContext h)
        {
            if (sec.Operator(h)) return null;
            return sec.OwnerSession(h)?.CardId ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");
        }
        app.MapGet("/api/uploads", (HttpContext h) =>
        {
            var only = Viewer(h);
            var up = Up();
            return Results.Json(new
            {
                enabled = up.Enabled,
                items = up.List(only).Select(x => new
                {
                    kind = x.Kind, file = x.File, playedAt = x.PlayedAt, bytes = x.Bytes, stageId = x.StageId, pilots = x.Pilots,
                    fromLm = x.CardId == 0, card = only is null && x.CardId != 0 ? ctx.Cards.FindById(x.CardId)?.Name : null,
                }),
            }, Json);
        });
        app.MapGet("/api/uploads/file", (HttpContext h, string? kind, string? file) =>
        {
            var only = Viewer(h);
            var up = Up();
            if (kind is null || file is null || up.PathOf(kind, file) is not { } path) throw new ApiException(404, "not_found", "No such upload.");
            if (only is { } me && CabUploads.CardOf(file) != me) throw new ApiException(404, "not_found", "No such upload.");
            return Results.File(path, kind == CabUploads.Captures ? "image/jpeg" : "application/octet-stream", file);
        });
    }
}
