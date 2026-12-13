using System.Text.Json;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Stats page: suit and burst usage (server-wide, and the signed-in card's own) and the leaderboards
/// (player level, solo and team class rate). Readable by the operator or a signed-in card owner; aggregate numbers,
/// names ("Hidden pilot" only for a card with no name) and the operator's own suit labels only. See <see cref="PlayStats"/>.
/// </summary>
public static class ClientStats
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var stats = new PlayStats(ctx.Db);
        long? Viewer(HttpContext h)
        {
            var own = sec.OwnerSession(h);
            if (own is null && !sec.Operator(h)) throw new ApiException(401, "signed_out", "Sign in with your card (or as the operator) to see stats.");
            return own?.CardId;
        }
        app.MapGet("/stats", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("stats.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/stats.js", () => ClientWeb.Static(ClientWeb.Asset("stats.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/stats/usage", (HttpContext h, string? scope) =>
        {
            var me = Viewer(h);
            var mine = scope == "mine";
            if (mine && me is null) throw new ApiException(403, "owner_only", "Sign in with your card to see your own suit usage.");
            var labels = FlairLabels.Load(rt.Config.DataDir);
            var u = stats.Usage(mine ? me : null);
            return Results.Json(new
            {
                scope = mine ? "mine" : "server", battles = u.Battles, cards = u.Cards,
                suits = u.Suits.Select(x => new { id = x.Id, name = labels.Suits.GetValueOrDefault(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? $"MS #{x.Id}", battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                bursts = u.Bursts.Select(x => new { id = x.Id, battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                signedIn = me is not null,
            }, Json);
        });
        app.MapGet("/api/stats/leaderboards", (HttpContext h) => Results.Json(stats.Boards(Viewer(h)), Json));
    }
}
