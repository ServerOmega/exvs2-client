using System.Text.Json;
using Exvs2.CardServer.Core.Matchmaking;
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
        // [2026-12-13 suit usage] The sources of the Suit usage page, the same ones the Leaderboards Server menu offers: "All servers" (the
        // master list), every saved server by its saved name, this Client's own cards ("This Client"), and the signed-in card ("My card").
        app.MapGet("/api/stats/usage/sources", (HttpContext h) =>
        {
            var me = Viewer(h);
            var saved = rt.Servers.List();
            var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
            var activeEntry = string.IsNullOrWhiteSpace(mm.MatchUrl) ? null : rt.Servers.FindByUrl(mm.MatchUrl);
            var hasMasters = new ClientMasterList(rt.Config.DataDir, ClientLeaderboards.MasterHandler).Masters.Count > 0;
            return Results.Json(new
            {
                servers = ClientLeaderboards.Picks(saved).Select(x => new { id = x.Id, name = x.Name }),
                activeServerId = activeEntry?.Id,
                // a matchmaker that is set but not saved by name is "active"; it is never shown by address
                activeUnsaved = activeEntry is null && !string.IsNullOrWhiteSpace(mm.MatchUrl) ? ActiveLabel(mm) : null,
                hasMasterList = hasMasters,
                signedIn = me is not null,
            }, Json);
        });
        app.MapGet("/api/stats/usage", async (HttpContext h, string? scope, CancellationToken ct) =>
        {
            var me = Viewer(h);
            var labels = FlairLabels.Load(rt.Config.DataDir);
            string SuitName(uint id) => labels.Suits.GetValueOrDefault(id.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? $"MS #{id}";
            var want = (scope ?? "").Trim();
            if (want is "" or "server" or "client" or "mine")
            {
                var mine = want == "mine";
                if (mine && me is null) throw new ApiException(403, "owner_only", "Sign in with your card to see your own suit usage.");
                var u = stats.Usage(mine ? me : null);
                return Results.Json(new
                {
                    scope = mine ? "mine" : "client", source = "local", available = true, battles = u.Battles, cards = u.Cards,
                    suits = u.Suits.Select(x => new { id = x.Id, name = SuitName(x.Id), battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                    bursts = u.Bursts.Select(x => new { id = x.Id, battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                    signedIn = me is not null,
                }, Json);
            }
            // community sources: the master list, or one saved server (by id; the browser never sends an address)
            using var boards = new UsageBoards(ClientLeaderboards.MasterHandler);
            UsageBoards.Result r;
            string label;
            if (want == "all")
            {
                label = "All servers";
                r = await AllServers(rt, boards, ct);
            }
            else if (want == "active")
            {
                var mm = ctx.Rooms is LiveMatchmaking live ? live.Settings : ctx.Config.Config.Matchmaking;
                if (string.IsNullOrWhiteSpace(mm.MatchUrl)) throw new ApiException(404, "server", "No matchmaker is set.");
                label = ActiveLabel(mm);
                r = await boards.FetchOne(label, mm.MatchUrl, null, ct);
            }
            else if (want.StartsWith("s:", StringComparison.Ordinal))
            {
                var saved = rt.Servers.List();
                var id = want[2..];
                var entry = saved.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ApiException(404, "server", "That server isn't on your server list.");
                label = ClientLeaderboards.Picks(saved).First(x => x.Id == entry.Id).Name;
                r = await boards.FetchOne(label, entry.MatchUrl, null, ct);
            }
            else throw new ApiException(400, "scope", "Unknown suit usage source.");
            return Results.Json(new
            {
                scope = want, source = "community", label, available = r.Available, tooOld = r.TooOld, reason = r.Reason,
                battles = r.Battles, cards = r.Cards, updatedUtc = r.UpdatedUtc,
                servers = new { listed = r.Servers.Listed, answered = r.Servers.Answered }, note = r.Note,
                suits = r.Suits.Select(x => new { id = x.Id, name = SuitName(x.Id), battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                bursts = r.Bursts.Select(x => new { id = x.Id, battles = x.Battles, wins = x.Wins, winRate = x.WinRate }),
                signedIn = me is not null,
            }, Json);
        });
        app.MapGet("/api/stats/leaderboards", (HttpContext h) => Results.Json(stats.Boards(Viewer(h)), Json));
    }

    /// <summary>The name for the matchmaker this Client is set to when it isn't saved by name: its label, else "This server". Never an address.</summary>
    static string ActiveLabel(Exvs2.CardServer.Core.Config.MatchmakingConfig mm) =>
        string.IsNullOrWhiteSpace(mm.Label) || mm.Label.Contains("://", StringComparison.Ordinal) ? "This server" : CombinedBoards.CleanText(mm.Label, CombinedBoards.MaxNameChars);

    /// <summary>Every server on the player's master list (by the player's saved name, else the list's name), added together.</summary>
    static async Task<UsageBoards.Result> AllServers(ClientRuntime rt, UsageBoards boards, CancellationToken ct)
    {
        var list = new ClientMasterList(rt.Config.DataDir, ClientLeaderboards.MasterHandler);
        if (list.Masters.Count == 0) return UsageBoards.Unavailable("No server list is set up, so there is no combined suit usage.");
        ClientMasterList.Result fetched;
        try { fetched = await list.FetchAsync(ct); }
        catch (Exception) { return UsageBoards.Unavailable("The server list could not be reached."); }
        var listed = new List<CombinedBoards.Listed>();
        foreach (var row in fetched.Rows)
        {
            var saved = rt.Servers.FindByUrl(row.MatchUrl)?.Label
                ?? (row.HttpsUrl is { Length: > 0 } hu ? rt.Servers.FindByUrl(hu)?.Label : null);
            var name = CombinedBoards.CleanText(!string.IsNullOrWhiteSpace(saved) ? saved : row.Name, CombinedBoards.MaxNameChars);
            if (name.Length == 0) continue;
            listed.Add(new CombinedBoards.Listed(name, row.MatchUrl, row.HttpsUrl));
        }
        return await boards.Fetch(listed, ct);
    }
}
