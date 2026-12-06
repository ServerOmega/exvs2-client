using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>Global / community leaderboards page in the left sidebar. Local cards always; community boards when the configured matchmaker exposes them.</summary>
public static class ClientLeaderboards
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    /// <summary>Tests can swap the HTTP handler used to reach the matchmaker.</summary>
    public static HttpMessageHandler? MatchmakerHandler { get; set; }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        // [2026-11-25 class-rank] grades for rates from the same LoadClassMatch bands the cabs get
        var stats = new PlayStats(ctx.Db, () => Exvs2.CardServer.Core.Game.GameTables.GradeThresholds(ctx.Config.Config.GameData.TablesPath));
        long? Viewer(HttpContext h)
        {
            var own = sec.OwnerSession(h);
            if (own is null && !sec.Operator(h)) throw new ApiException(401, "signed_out", "Sign in with your card (or as the operator) to see leaderboards.");
            return own?.CardId;
        }

        app.MapGet("/leaderboards", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("leaderboard.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/leaderboard.js", () => ClientWeb.Static(ClientWeb.Asset("leaderboard.js"), "text/javascript; charset=utf-8"));

        app.MapGet("/api/leaderboards", async (HttpContext h, CancellationToken ct) =>
        {
            var me = Viewer(h);
            var local = stats.Boards(me);
            IReadOnlyList<CommunityBoards.Page> community;
            var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var secret = ConfigLoader.TagSecret(ctx.Config);
            using var boards = new CommunityBoards(MatchmakerHandler);
            community = await boards.Fetch(mm, secret, 200, ct);
            // [2026-11-24 leaderboard-fix] why the community boards may be empty: this Client's last snapshot try
            var last = sec.Operator(h) ? rt.Parity.Boards.Last : null;
            return Results.Json(new
            {
                local,
                community,
                matchmaker = string.IsNullOrWhiteSpace(mm.Label) ? mm.EffectiveTagUrl() : mm.Label,
                topClass = PlayStats.TopClass,
                snapshot = last is null ? null : new { at = last.At, ok = last.Ok, status = last.Status, error = last.Error, message = last.Message, cards = last.Cards },
            }, Json);
        });
    }
}
