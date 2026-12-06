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
    /// <summary>[2026-12-06 combined board] Tests can swap the HTTP handler used for the master list and public boards.</summary>
    public static HttpMessageHandler? MasterHandler { get; set; }

    /// <summary>Shown on the community boards: they only count confirmed online matches, not this PC's own LM.</summary>
    public const string ConfirmedOnly =
        "These boards only count confirmed online matches. Matches on this PC stay on This Client.";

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
            var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var secret = ConfigLoader.TagSecret(ctx.Config);
            using var boards = new CommunityBoards(MatchmakerHandler);
            using var combinedBoards = new CombinedBoards(MasterHandler);
            // [2026-12-06 combined board] both asked at once, so the page waits for the slower one, not both
            var communityTask = boards.Fetch(mm, secret, 200, ct);
            var combinedTask = Combined(rt, combinedBoards, ct);
            var community = await communityTask;
            var combined = await combinedTask;
            // [2026-11-24 leaderboard-fix] why the community boards may be empty: this Client's last snapshot try
            var last = sec.Operator(h) ? rt.Parity.Boards.Last : null;
            // never send an address: a missing saved name is omitted and the page says "This server"
            var label = string.IsNullOrWhiteSpace(mm.Label) || mm.Label.Contains("://", StringComparison.Ordinal) ? null : mm.Label;
            return Results.Json(new
            {
                local,
                community,
                communityRule = ConfirmedOnly,
                // [2026-12-06 combined board] "All servers": the master's merged board (one row per pilot), else every listed matchmaker (one row per server a pilot played on)
                combined = new { available = combined.Available, merged = combined.Merged, reason = combined.Reason, note = combined.Note,
                    listed = combined.Servers.Listed, answered = combined.Servers.Answered, boards = combined.Pages },
                matchmaker = label,
                topClass = PlayStats.TopClass,
                snapshot = last is null ? null : new { at = last.At, ok = last.Ok, status = last.Status, error = last.Error, message = last.Message, cards = last.Cards },
            }, Json);
        });
    }

    static async Task<CombinedBoards.Result> Combined(ClientRuntime rt, CombinedBoards boards, CancellationToken ct)
    {
        var list = new ClientMasterList(rt.Config.DataDir, MasterHandler);
        // [2026-12-06 combined board] the master's own merged board first (one row per pilot, no ids); when the player's master
        // list doesn't offer it yet, the servers' public boards below (one row per server a pilot played on)
        var merged = await MasterBoards.Fetch(list.Masters, MasterHandler, 200, ct);
        if (merged.Available) return merged;
        ClientMasterList.Result fetched;
        try { fetched = await list.FetchAsync(ct); }
        catch (Exception) { return CombinedBoards.Unavailable("The server list could not be reached."); }
        var listed = new List<CombinedBoards.Listed>();
        foreach (var row in fetched.Rows)
        {
            var saved = rt.Servers.FindByUrl(row.MatchUrl)?.Label
                ?? (row.HttpsUrl is { Length: > 0 } hu ? rt.Servers.FindByUrl(hu)?.Label : null);
            var name = CombinedBoards.CleanText(!string.IsNullOrWhiteSpace(saved) ? saved : row.Name, CombinedBoards.MaxNameChars);
            if (name.Length == 0) continue;
            listed.Add(new CombinedBoards.Listed(name, row.MatchUrl, row.HttpsUrl));
        }
        return await boards.Fetch(listed, 200, ct);
    }
}
